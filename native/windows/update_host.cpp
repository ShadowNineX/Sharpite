#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <aclapi.h>
#include <bcrypt.h>
#include <objbase.h>
#include <shellapi.h>
#include <array>
#include <filesystem>
#include <string>
#include <vector>

namespace {
    class handle {
    public:
        explicit handle(HANDLE value) : value_(value) {}
        ~handle() { close(); }
        handle(const handle&) = delete;
        handle& operator=(const handle&) = delete;
        explicit operator bool() const { return value_ && value_ != INVALID_HANDLE_VALUE; }
        HANDLE get() const { return value_; }
        void close() {
            if (*this) CloseHandle(value_);
            value_ = nullptr;
        }
    private:
        HANDLE value_;
    };

    struct mutex_ownership {
        HANDLE mutex;
        ~mutex_ownership() { ReleaseMutex(mutex); }
    };

    std::wstring quote(const std::wstring& argument) {
        std::wstring command = L"\"";
        size_t slashes = 0;
        for (const auto character : argument) {
            if (character == L'\\') { ++slashes; continue; }
            command.append(character == L'"' ? 2 * slashes + 1 : slashes, L'\\');
            command.push_back(character);
            slashes = 0;
        }
        command.append(2 * slashes, L'\\');
        command.push_back(L'"');
        return command;
    }

    bool read_number(const wchar_t* text, unsigned long long& result) {
        if (!*text) return false;
        for (auto cursor = text; *cursor; ++cursor)
            if (*cursor < L'0' || *cursor > L'9') return false;
        wchar_t* end = nullptr;
        errno = 0;
        result = wcstoull(text, &end, 10);
        return errno != ERANGE && *end == L'\0';
    }

    bool write_result_file(const std::filesystem::path& path, const std::string& contents) {
        handle file(CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        if (!file) return false;
        DWORD written = 0;
        const auto size = static_cast<DWORD>(contents.size());
        return WriteFile(file.get(), contents.data(), size, &written, nullptr) && written == size;
    }

    int finish(const std::filesystem::path& directory, const char* stage, DWORD code) {
        const auto pending = directory / L"result.pending";
        const auto result = directory / L"result.json";
        const std::string contents = "{\"stage\":\"" + std::string(stage) + "\",\"code\":" + std::to_string(code) + "}";
        if (write_result_file(pending, contents)) MoveFileW(pending.c_str(), result.c_str());
        return code == 0 ? 0 : 1;
    }

    bool verify(HANDLE file, const std::wstring& expected) {
        BY_HANDLE_FILE_INFORMATION info{};
        if (!GetFileInformationByHandle(file, &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))) return false;
        BCRYPT_ALG_HANDLE algorithm = nullptr;
        if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return false;
        BCRYPT_HASH_HANDLE hash = nullptr;
        auto valid = BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0;
        std::array<unsigned char, 65536> buffer{};
        while (valid) {
            DWORD count = 0;
            if (!ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &count, nullptr)) { valid = false; break; }
            if (!count) break;
            valid = BCryptHashData(hash, buffer.data(), count, 0) >= 0;
        }
        std::array<unsigned char, 32> digest{};
        valid = valid && BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0) >= 0;
        if (hash) BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(algorithm, 0);
        if (!valid) return false;
        constexpr wchar_t hex[] = L"0123456789ABCDEF";
        std::wstring actual;
        for (const auto byte : digest) { actual.push_back(hex[byte >> 4]); actual.push_back(hex[byte & 15]); }
        return actual == expected;
    }

    DWORD install(const std::filesystem::path& package, bool msi, bool& launched) {
        const auto directory = package.parent_path();
        std::filesystem::path executable = package;
        std::wstring arguments;
        if (msi) {
            wchar_t system[MAX_PATH]{};
            const auto length = GetSystemDirectoryW(system, MAX_PATH);
            if (!length || length >= MAX_PATH) return ERROR_PATH_NOT_FOUND;
            executable = std::filesystem::path(system) / L"msiexec.exe";
            arguments = L"/i " + quote(package.wstring()) + L" /passive /norestart";
        }
        SHELLEXECUTEINFOW start{};
        start.cbSize = sizeof(start);
        start.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
        start.lpVerb = L"open";
        start.lpFile = executable.c_str();
        start.lpParameters = arguments.c_str();
        start.lpDirectory = directory.c_str();
        start.nShow = SW_SHOWNORMAL;
        if (!ShellExecuteExW(&start)) return GetLastError();
        handle process(start.hProcess);
        if (!process) return ERROR_INVALID_HANDLE;
        launched = true;
        if (WaitForSingleObject(process.get(), INFINITE) != WAIT_OBJECT_0) return GetLastError();
        DWORD code = 0;
        return GetExitCodeProcess(process.get(), &code) ? code : GetLastError();
    }

    DWORD launch(const wchar_t* executable, const wchar_t* directory, int argc, wchar_t** argv,
        int first_argument, PROCESS_INFORMATION& process) {
        auto command = quote(executable);
        for (int i = first_argument; i < argc; ++i) command += L" " + quote(argv[i]);
        STARTUPINFOW start{};
        start.cb = sizeof(start);
        if (!CreateProcessW(executable, command.data(), nullptr, nullptr, FALSE, 0, nullptr, directory, &start, &process))
            return GetLastError();
        CloseHandle(process.hThread);
        return ERROR_SUCCESS;
    }

    DWORD restart(const wchar_t* executable, const wchar_t* directory, int argc, wchar_t** argv, int first_argument = 8) {
        PROCESS_INFORMATION process{};
        const auto error = launch(executable, directory, argc, argv, first_argument, process);
        const handle running(process.hProcess);
        return error;
    }

    struct file_identity {
        unsigned long long volume, index, last_write, size;

        static unsigned long long combine(DWORD high, DWORD low) {
            return (static_cast<unsigned long long>(high) << 32) | low;
        }
        bool read(HANDLE file) {
            BY_HANDLE_FILE_INFORMATION info{};
            if (!GetFileInformationByHandle(file, &info) ||
                (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) return false;
            volume = info.dwVolumeSerialNumber;
            index = combine(info.nFileIndexHigh, info.nFileIndexLow);
            last_write = combine(info.ftLastWriteTime.dwHighDateTime, info.ftLastWriteTime.dwLowDateTime);
            size = combine(info.nFileSizeHigh, info.nFileSizeLow);
            return true;
        }
        bool matches(HANDLE file) const {
            file_identity actual{};
            return actual.read(file) && volume == actual.volume && index == actual.index &&
                last_write == actual.last_write && size == actual.size;
        }
    };

    bool is_parent_image(HANDLE parent, const wchar_t* target) {
        std::wstring name(32768, L'\0');
        auto length = static_cast<DWORD>(name.size());
        return QueryFullProcessImageNameW(parent, 0, name.data(), &length) &&
            CompareStringOrdinal(name.data(), static_cast<int>(length), target, -1, TRUE) == CSTR_EQUAL;
    }

    DWORD preserve_permissions(HANDLE original, HANDLE replacement) {
        PACL acl = nullptr;
        PSECURITY_DESCRIPTOR security = nullptr;
        auto error = GetSecurityInfo(original, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
            nullptr, nullptr, &acl, nullptr, &security);
        if (error) return error;
        SECURITY_DESCRIPTOR_CONTROL control{};
        DWORD revision = 0;
        if (!GetSecurityDescriptorControl(security, &control, &revision)) error = GetLastError();
        else {
            const auto protection = (control & SE_DACL_PROTECTED)
                ? PROTECTED_DACL_SECURITY_INFORMATION : UNPROTECTED_DACL_SECURITY_INFORMATION;
            error = SetSecurityInfo(replacement, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | protection,
                nullptr, nullptr, acl, nullptr);
        }
        LocalFree(security);
        return error;
    }

    DWORD replace_by_handle(HANDLE source, const std::filesystem::path& destination) {
        const auto name = destination.wstring();
        const auto bytes = static_cast<DWORD>(name.size() * sizeof(wchar_t));
        // FileRenameInfoEx permits replacing the name while this helper holds the old file open.
        constexpr DWORD replace_existing = 0x1, posix_semantics = 0x2;
        std::vector<unsigned char> storage(sizeof(FILE_RENAME_INFO) + bytes);
        auto info = reinterpret_cast<FILE_RENAME_INFO*>(storage.data());
        info->Flags = replace_existing | posix_semantics;
        info->FileNameLength = bytes;
        memcpy(info->FileName, name.data(), bytes);
        const auto deadline = GetTickCount64() + 10000;
        for (;;) {
            if (SetFileInformationByHandle(source, FileRenameInfoEx, info, static_cast<DWORD>(storage.size())))
                return ERROR_SUCCESS;
            const auto error = GetLastError();
            if ((error != ERROR_SHARING_VIOLATION && error != ERROR_LOCK_VIOLATION && error != ERROR_ACCESS_DENIED) ||
                GetTickCount64() >= deadline) return error;
            Sleep(100);
        }
    }

    DWORD wait_for_pipe(HANDLE pipe, OVERLAPPED& operation, HANDLE child, DWORD timeout, DWORD& transferred) {
        const HANDLE pending[] = { operation.hEvent, child };
        const auto wait = WaitForMultipleObjects(2, pending, FALSE, timeout);
        if (wait == WAIT_OBJECT_0 && GetOverlappedResult(pipe, &operation, &transferred, FALSE)) return ERROR_SUCCESS;
        const auto error = wait == WAIT_TIMEOUT ? ERROR_TIMEOUT :
            wait == WAIT_OBJECT_0 + 1 ? ERROR_PROCESS_ABORTED : GetLastError();
        CancelIoEx(pipe, &operation);
        // Drain the kernel's reference before the overlapped structure goes out of scope.
        GetOverlappedResult(pipe, &operation, &transferred, TRUE);
        return error;
    }

    DWORD wait_for_portable_start(HANDLE pipe, const PROCESS_INFORMATION& child, const std::string& expected) {
        constexpr DWORD timeout = 45000;
        const auto deadline = GetTickCount64() + timeout;
        handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event) return GetLastError();
        OVERLAPPED connection{};
        connection.hEvent = event.get();
        DWORD count = 0;
        if (!ConnectNamedPipe(pipe, &connection)) {
            const auto error = GetLastError();
            if (error == ERROR_IO_PENDING) {
                if (const auto wait = wait_for_pipe(pipe, connection, child.hProcess, timeout, count)) return wait;
            }
            else if (error != ERROR_PIPE_CONNECTED) return error;
        }
        ULONG pid = 0;
        if (!GetNamedPipeClientProcessId(pipe, &pid) || pid != child.dwProcessId) return ERROR_INVALID_DATA;

        auto message = std::string(expected.size() + 1, '\0');
        OVERLAPPED read{};
        read.hEvent = event.get();
        ResetEvent(event.get());
        if (!ReadFile(pipe, message.data(), static_cast<DWORD>(message.size()), &count, &read)) {
            const auto error = GetLastError();
            if (error != ERROR_IO_PENDING) return error;
            const auto now = GetTickCount64();
            if (const auto wait = wait_for_pipe(pipe, read, child.hProcess,
                now < deadline ? static_cast<DWORD>(deadline - now) : 0, count)) return wait;
        }
        message.resize(count);
        return message == expected ? ERROR_SUCCESS : ERROR_INVALID_DATA;
    }

    int replace_portable(const std::filesystem::path& directory, const file_identity& original, int argc, wchar_t** argv) {
        constexpr int first_argument = 14;
        const std::filesystem::path target(argv[6]);
        const auto package = directory / L"package.exe";
        const auto backup = directory / L"previous.exe";
        const auto staging_name = directory.filename().wstring();
        const auto prefix = std::wstring(L".sharpite-win-update-");
        if (staging_name.compare(0, prefix.size(), prefix) != 0 ||
            CompareStringOrdinal(directory.parent_path().c_str(), -1, target.parent_path().c_str(), -1, TRUE) != CSTR_EQUAL)
            return finish(directory, "arguments", ERROR_INVALID_PARAMETER);
        const auto nonce = staging_name.substr(prefix.size());
        if (nonce.size() != 32 || nonce.find_first_not_of(L"0123456789abcdef") != std::wstring::npos)
            return finish(directory, "arguments", ERROR_INVALID_PARAMETER);

        const auto app_id = std::wstring(argv[8]);
        const auto version = std::wstring(argv[9]);
        if (app_id.empty() || app_id.size() > 200 || version.empty() || version.size() > 128 ||
            app_id.find_first_not_of(L"0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._-") != std::wstring::npos ||
            version.find_first_not_of(L"0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz.+-") != std::wstring::npos)
            return finish(directory, "arguments", ERROR_INVALID_PARAMETER);
        std::string expected;
        for (const auto character : app_id + L"\n" + version) expected.push_back(static_cast<char>(character));
        const auto pipe_path = L"\\\\.\\pipe\\sharpite-win-" + nonce;
        handle pipe(CreateNamedPipeW(pipe_path.c_str(), PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_REJECT_REMOTE_CLIENTS, 1, 0, 512, 0, nullptr));
        if (!pipe) return finish(directory, "readiness-pipe", GetLastError());

        handle existing(CreateFileW(target.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        if (!existing || !original.matches(existing.get())) return finish(directory, "target-changed", ERROR_INVALID_DATA);
        const auto still_installed = [&] {
            const handle current(CreateFileW(target.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
            return current && original.matches(current.get());
        };
        const auto leave_unchanged = [&](const char* stage, DWORD failure) {
            if (!still_installed()) return finish(directory, "target-changed", ERROR_INVALID_DATA);
            if (const auto relaunch = restart(argv[6], argv[7], argc, argv, first_argument))
                return finish(directory, "restart-original", relaunch);
            return finish(directory, stage, failure);
        };
        handle staged(CreateFileW(package.c_str(), GENERIC_READ | DELETE | WRITE_DAC, FILE_SHARE_READ | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN, nullptr));
        if (!staged || !verify(staged.get(), argv[4])) return leave_unchanged("verify", ERROR_INVALID_DATA);
        file_identity replacement{};
        if (!replacement.read(staged.get()) || replacement.volume != original.volume)
            return leave_unchanged("staging", ERROR_NOT_SAME_DEVICE);
        if (const auto permissions = preserve_permissions(existing.get(), staged.get()))
            return leave_unchanged("permissions", permissions);
        if (!CreateHardLinkW(backup.c_str(), target.c_str(), nullptr)) return leave_unchanged("backup", GetLastError());
        const handle saved(CreateFileW(backup.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        if (!saved || !original.matches(saved.get()) || !still_installed())
            return finish(directory, "target-changed", ERROR_INVALID_DATA);
        if (const auto swap = replace_by_handle(staged.get(), target)) return leave_unchanged("replace", swap);
        staged.close();
        existing.close();

        PROCESS_INFORMATION process{};
        DWORD error = ERROR_SUCCESS;
        if (!SetEnvironmentVariableW(L"SHARPITE_WINDOWS_UPDATE_READY", nonce.c_str())) error = GetLastError();
        else {
            error = launch(argv[6], argv[7], argc, argv, first_argument, process);
            SetEnvironmentVariableW(L"SHARPITE_WINDOWS_UPDATE_READY", nullptr);
        }
        handle child(process.hProcess);
        if (!error) error = wait_for_portable_start(pipe.get(), process, expected);
        if (!error) return finish(directory, "complete", ERROR_SUCCESS);
        pipe.close();

        if (child) {
            if (WaitForSingleObject(child.get(), 0) == WAIT_TIMEOUT)
                TerminateProcess(child.get(), ERROR_PROCESS_ABORTED);
            if (WaitForSingleObject(child.get(), 5000) != WAIT_OBJECT_0) return finish(directory, "rollback-stop", error);
            child.close();
        }
        handle failed_image(CreateFileW(target.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        handle previous(CreateFileW(backup.c_str(), GENERIC_READ | DELETE, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        if (!failed_image || !replacement.matches(failed_image.get()) || !previous || !original.matches(previous.get()))
            return finish(directory, "rollback-target", ERROR_INVALID_DATA);
        if (const auto recovery = replace_by_handle(previous.get(), target)) return finish(directory, "rollback", recovery);
        previous.close();
        failed_image.close();
        if (const auto relaunch = restart(argv[6], argv[7], argc, argv, first_argument))
            return finish(directory, "rollback-restart", relaunch);
        return finish(directory, "rolled-back", error);
    }

    int apply(const std::filesystem::path& directory, int argc, wchar_t** argv) {
        const std::wstring kind(argv[1]);
        const bool portable = kind == L"portable";
        if (kind != L"msi" && kind != L"exe" && !portable) return finish(directory, "arguments", ERROR_INVALID_PARAMETER);
        unsigned long long parent_id = 0, created_at = 0;
        if (!read_number(argv[2], parent_id) || !parent_id || parent_id > MAXDWORD ||
            !read_number(argv[3], created_at) || !created_at || wcslen(argv[4]) != 64 || wcslen(argv[5]) != 32 ||
            !std::filesystem::path(argv[6]).is_absolute() || !std::filesystem::path(argv[7]).is_absolute())
            return finish(directory, "arguments", ERROR_INVALID_PARAMETER);

        const auto gate_name = L"Local\\SharpiteInstaller-" + std::wstring(argv[5]);
        handle gate(CreateMutexW(nullptr, FALSE, gate_name.c_str()));
        if (!gate) return finish(directory, "lock", GetLastError());
        const auto acquired = WaitForSingleObject(gate.get(), 0);
        if (acquired != WAIT_OBJECT_0 && acquired != WAIT_ABANDONED)
            return finish(directory, "lock", acquired == WAIT_TIMEOUT ? ERROR_BUSY : GetLastError());
        const mutex_ownership ownership{ gate.get() };
        handle parent(OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, static_cast<DWORD>(parent_id)));
        if (!parent) return finish(directory, "parent", GetLastError());
        FILETIME created{}, exited{}, kernel{}, user{};
        if (!GetProcessTimes(parent.get(), &created, &exited, &kernel, &user)) return finish(directory, "parent", GetLastError());
        const auto file_time = (static_cast<unsigned long long>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
        if (file_time != created_at) return finish(directory, "parent", ERROR_INVALID_PARAMETER);
        file_identity original{};
        if (portable && (argc < 14 || !is_parent_image(parent.get(), argv[6]) ||
            !read_number(argv[10], original.volume) || !read_number(argv[11], original.index) ||
            !read_number(argv[12], original.last_write) || !read_number(argv[13], original.size)))
            return finish(directory, "target", ERROR_INVALID_PARAMETER);

        if (!write_result_file(directory / L"ready", "")) return finish(directory, "handoff", GetLastError());
        const auto wait = WaitForSingleObject(parent.get(), 120000);
        if (wait != WAIT_OBJECT_0) return finish(directory, "parent", wait == WAIT_TIMEOUT ? ERROR_TIMEOUT : GetLastError());
        DWORD exit_code = 0;
        if (!GetExitCodeProcess(parent.get(), &exit_code)) return finish(directory, "parent", GetLastError());
        if (exit_code) return finish(directory, "parent-exit", exit_code);
        if (GetFileAttributesW((directory / L"apply").c_str()) == INVALID_FILE_ATTRIBUTES)
            return finish(directory, "handoff", ERROR_CANCELLED);
        if (portable) {
            parent.close();
            return replace_portable(directory, original, argc, argv);
        }

        const auto package = directory / (kind == L"msi" ? L"package.msi" : L"package.exe");
        bool verified = false, launched = false;
        DWORD code = 0;
        {
            // Hold the authenticated file open without write or delete sharing while setup reads it.
            handle file(CreateFileW(package.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN, nullptr));
            if (!file) return finish(directory, "verify", GetLastError());
            verified = verify(file.get(), argv[4]);
            if (verified) code = install(package, kind == L"msi", launched);
        }
        if (!verified) {
            DeleteFileW(package.c_str());
            return finish(directory, "verify", ERROR_INVALID_DATA);
        }
        if (launched) DeleteFileW(package.c_str());
        if (!launched) return finish(directory, "installer-start", code);
        if (code == ERROR_SUCCESS_REBOOT_REQUIRED || code == ERROR_SUCCESS_REBOOT_INITIATED)
            return finish(directory, "reboot-required", code);
        if (code) return finish(directory, "installer-exit", code);
        const auto restart_code = restart(argv[6], argv[7], argc, argv);
        return finish(directory, restart_code ? "restart" : "complete", restart_code);
    }
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 8) return 1;
    std::array<wchar_t, 32768> executable{};
    const auto length = GetModuleFileNameW(nullptr, executable.data(), static_cast<DWORD>(executable.size()));
    if (!length || length >= executable.size()) return 1;
    const auto directory = std::filesystem::path(executable.data()).parent_path();
    const auto initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    if (FAILED(initialized)) return finish(directory, "helper", static_cast<DWORD>(initialized));
    int result = 1;
    try { result = apply(directory, argc, argv); }
    catch (...) { result = finish(directory, "helper", ERROR_GEN_FAILURE); }
    CoUninitialize();
    return result;
}
