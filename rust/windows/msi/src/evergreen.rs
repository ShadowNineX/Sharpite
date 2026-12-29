//! Microsoft bootstrapper acquisition and guarded launch from a protected staging directory.
use std::{
    ffi::c_void,
    fs::{self, File, OpenOptions},
    io::{self, Write},
    mem::size_of,
    os::windows::{
        ffi::OsStrExt,
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Component, Path, PathBuf, Prefix},
    process::{Command, ExitStatus},
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows_sys::{
    w,
    Win32::{
        Networking::WinHttp::*,
        Security::{
            Cryptography::{
                szOID_COMMON_NAME, CertGetNameStringW, CryptHashToBeSigned, CERT_NAME_ATTR_TYPE,
            },
            WinTrust::*,
        },
        Storage::FileSystem::{
            GetDriveTypeW, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT,
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_LIST_DIRECTORY,
            FILE_READ_ATTRIBUTES, FILE_SHARE_READ, FILE_SHARE_WRITE,
        },
    },
};

const BOOTSTRAPPER: &str = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
const OUTBOUND_TIMEOUT: i32 = 8_000;
const MAX_BOOTSTRAPPER: usize = 16 * 1024 * 1024;
const MAX_REDIRECTS: usize = 4;
const DRIVE_FIXED: u32 = 3;

#[derive(Debug)]
#[allow(dead_code)] // Rich errors support focused diagnostics in acquisition tests.
pub(crate) enum EvergreenError {
    UnsafeStage,
    UnsafeUrl,
    HttpStatus(u32),
    Network(io::Error),
    TransferTimeout,
    ResponseSize,
    Trust(i32),
    Publisher,
    File(io::Error),
}

pub(crate) struct VerifiedBootstrapper {
    path: PathBuf,
    reader: Option<File>,
    _directories: Vec<File>,
}

impl VerifiedBootstrapper {
    pub(crate) fn install_silently(&self) -> io::Result<ExitStatus> {
        Command::new(&self.path)
            .args(["/silent", "/install"])
            .current_dir(
                self.path
                    .parent()
                    .expect("verified staging path has a parent"),
            )
            .status()
    }

    #[cfg(test)]
    fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for VerifiedBootstrapper {
    fn drop(&mut self) {
        // Close the read guard before unlinking the private file.
        self.reader.take();
        let _ = fs::remove_file(&self.path);
    }
}

// The caller must stage under a DACL appropriate to its installer scope. Untrusted users
// must not have write, delete, rename or reparse rights on the directory or its parents.
pub(crate) fn stage_bootstrapper(directory: &Path) -> Result<VerifiedBootstrapper, EvergreenError> {
    stage_with(directory, download_bootstrapper)
}

fn stage_with(
    directory: &Path,
    download: impl FnOnce(&mut File) -> Result<(), EvergreenError>,
) -> Result<VerifiedBootstrapper, EvergreenError> {
    let directories = lock_staging_directory(directory)?;
    let path = directory.join("MicrosoftEdgeWebview2Setup.exe");
    let mut writer = OpenOptions::new()
        .write(true)
        .create_new(true)
        .share_mode(0)
        .open(&path)
        .map_err(EvergreenError::File)?;
    let result = (|| {
        download(&mut writer)?;
        writer.sync_all().map_err(EvergreenError::File)
    })();
    drop(writer);

    let ready = result.and_then(|()| {
        let guard = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&path)
            .map_err(EvergreenError::File)?;
        let metadata = guard.metadata().map_err(EvergreenError::File)?;
        if !metadata.is_file() || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Err(EvergreenError::UnsafeStage);
        }
        verify(&path, &guard)?;
        Ok(guard)
    });
    match ready {
        Ok(reader) => Ok(VerifiedBootstrapper {
            path,
            reader: Some(reader),
            _directories: directories,
        }),
        Err(error) => {
            let _ = fs::remove_file(&path);
            Err(error)
        }
    }
}

pub(crate) fn lock_staging_directory(directory: &Path) -> Result<Vec<File>, EvergreenError> {
    let mut components = directory.components();
    let Some(Component::Prefix(prefix)) = components.next() else {
        return Err(EvergreenError::UnsafeStage);
    };
    if !matches!(prefix.kind(), Prefix::Disk(_)) || components.next() != Some(Component::RootDir) {
        return Err(EvergreenError::UnsafeStage);
    }
    let mut ancestor = PathBuf::from(prefix.as_os_str());
    ancestor.push(r"\");
    let root: Vec<u16> = ancestor.as_os_str().encode_wide().chain([0]).collect();
    if unsafe { GetDriveTypeW(root.as_ptr()) } != DRIVE_FIXED {
        return Err(EvergreenError::UnsafeStage);
    }
    let mut locks = vec![lock_directory(&ancestor)?];
    for component in components {
        let Component::Normal(name) = component else {
            return Err(EvergreenError::UnsafeStage);
        };
        let text = name.to_string_lossy();
        if text.contains(':') || text.ends_with(['.', ' ']) {
            return Err(EvergreenError::UnsafeStage);
        }
        ancestor.push(name);
        locks.push(lock_directory(&ancestor)?);
    }
    if locks.len() == 1 {
        return Err(EvergreenError::UnsafeStage);
    }
    Ok(locks)
}

fn lock_directory(ancestor: &Path) -> Result<File, EvergreenError> {
    lock_directory_with_access(ancestor, 0)
}

pub(crate) fn lock_directory_with_access(
    ancestor: &Path,
    access: u32,
) -> Result<File, EvergreenError> {
    let lock = OpenOptions::new()
        // List access participates in file sharing. Metadata access alone does not.
        .access_mode(FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | access)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(ancestor)
        .map_err(EvergreenError::File)?;
    let attrs = lock
        .metadata()
        .map_err(EvergreenError::File)?
        .file_attributes();
    if attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) != FILE_ATTRIBUTE_DIRECTORY
    {
        return Err(EvergreenError::UnsafeStage);
    }
    Ok(lock)
}

fn trusted_url(url: &str) -> Option<(&str, &str)> {
    if url.len() > 2_048
        || !url
            .bytes()
            .all(|c| c.is_ascii_graphic() && c != b'\\' && c != b'#')
    {
        return None;
    }
    if url == BOOTSTRAPPER {
        return Some(("go.microsoft.com", "/fwlink/p/?LinkId=2124703"));
    }
    let (host, tail) = url.strip_prefix("https://")?.split_once('/')?;
    if !host.eq_ignore_ascii_case("msedge.sf.dl.delivery.mp.microsoft.com") {
        return None;
    }
    let endpoint = tail.split_once('?').map_or(tail, |(path, _)| path);
    let (file_id, file_name) = endpoint
        .strip_prefix("filestreamingservice/files/")?
        .split_once('/')?;
    if file_id.is_empty()
        || !file_id
            .bytes()
            .all(|byte| byte.is_ascii_hexdigit() || byte == b'-')
        || !file_name.eq_ignore_ascii_case("MicrosoftEdgeWebview2Setup.exe")
    {
        return None;
    }
    Some((host, &url[url.len() - tail.len() - 1..]))
}

struct HttpHandle(*mut c_void);

impl HttpHandle {
    fn new(raw: *mut c_void) -> Result<Self, EvergreenError> {
        if raw.is_null() {
            Err(network_error())
        } else {
            Ok(Self(raw))
        }
    }

    fn option(&self, option: u32, value: u32) -> Result<(), EvergreenError> {
        // SAFETY: the live WinHTTP handle and a DWORD option buffer are valid for the call.
        network(unsafe { WinHttpSetOption(self.0, option, (&value as *const u32).cast(), 4) })
    }
}

impl Drop for HttpHandle {
    fn drop(&mut self) {
        // SAFETY: each handle is owned by one wrapper and closed after its descendants.
        unsafe { WinHttpCloseHandle(self.0) };
    }
}

fn network_error() -> EvergreenError {
    EvergreenError::Network(io::Error::last_os_error())
}

fn network(success: i32) -> Result<(), EvergreenError> {
    if success == 0 {
        Err(network_error())
    } else {
        Ok(())
    }
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

fn check_deadline(started: Instant) -> Result<(), EvergreenError> {
    if started.elapsed() > Duration::from_secs(60) {
        Err(EvergreenError::TransferTimeout)
    } else {
        Ok(())
    }
}

fn download_bootstrapper(writer: &mut File) -> Result<(), EvergreenError> {
    let started = Instant::now();
    // SAFETY: fixed strings and owned WinHTTP handles are valid throughout the synchronous calls.
    unsafe {
        let session = HttpHandle::new(WinHttpOpen(
            w!("Sharpite installer"),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            null(),
            null(),
            0,
        ))?;
        session.option(
            WINHTTP_OPTION_SECURE_PROTOCOLS,
            WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2,
        )?;
        network(WinHttpSetTimeouts(
            session.0,
            OUTBOUND_TIMEOUT,
            OUTBOUND_TIMEOUT,
            OUTBOUND_TIMEOUT,
            OUTBOUND_TIMEOUT,
        ))?;
        let mut url = BOOTSTRAPPER.to_owned();
        for redirect in 0..=MAX_REDIRECTS {
            check_deadline(started)?;
            let (host, path) = trusted_url(&url).ok_or(EvergreenError::UnsafeUrl)?;
            let connection =
                HttpHandle::new(WinHttpConnect(session.0, wide(host).as_ptr(), 443, 0))?;
            let request = HttpHandle::new(WinHttpOpenRequest(
                connection.0,
                w!("GET"),
                wide(path).as_ptr(),
                null(),
                null(),
                null(),
                WINHTTP_FLAG_SECURE,
            ))?;
            request.option(
                WINHTTP_OPTION_REDIRECT_POLICY,
                WINHTTP_OPTION_REDIRECT_POLICY_NEVER,
            )?;
            request.option(
                WINHTTP_OPTION_DISABLE_FEATURE,
                WINHTTP_DISABLE_COOKIES | WINHTTP_DISABLE_AUTHENTICATION,
            )?;
            request.option(WINHTTP_OPTION_MAX_RESPONSE_HEADER_SIZE, 16 * 1024)?;
            network(WinHttpSendRequest(request.0, null(), 0, null(), 0, 0, 0))?;
            check_deadline(started)?;
            network(WinHttpReceiveResponse(request.0, null_mut()))?;
            let mut status = 0u32;
            network(WinHttpQueryHeaders(
                request.0,
                WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                null(),
                (&mut status as *mut u32).cast(),
                &mut 4,
                null_mut(),
            ))?;
            if status == 200 {
                return write_response(&request, writer, started);
            }
            if matches!(status, 301 | 302 | 303 | 307 | 308) && redirect < MAX_REDIRECTS {
                let mut location = [0u16; 2_049];
                let mut length = size_of::<[u16; 2_049]>() as u32;
                network(WinHttpQueryHeaders(
                    request.0,
                    WINHTTP_QUERY_LOCATION,
                    null(),
                    location.as_mut_ptr().cast(),
                    &mut length,
                    null_mut(),
                ))?;
                let end = location
                    .iter()
                    .position(|&unit| unit == 0)
                    .ok_or(EvergreenError::UnsafeUrl)?;
                url =
                    String::from_utf16(&location[..end]).map_err(|_| EvergreenError::UnsafeUrl)?;
            } else {
                return Err(EvergreenError::HttpStatus(status));
            }
        }
        Err(EvergreenError::UnsafeUrl)
    }
}

unsafe fn write_response(
    request: &HttpHandle,
    writer: &mut File,
    started: Instant,
) -> Result<(), EvergreenError> {
    let mut buffer = [0u8; 16 * 1024];
    let mut written = 0;
    loop {
        check_deadline(started)?;
        let mut read = 0;
        network(WinHttpReadData(
            request.0,
            buffer.as_mut_ptr().cast(),
            buffer.len() as u32,
            &mut read,
        ))?;
        check_deadline(started)?;
        if read == 0 {
            return if written > 0 {
                Ok(())
            } else {
                Err(EvergreenError::ResponseSize)
            };
        }
        written += read as usize;
        if written > MAX_BOOTSTRAPPER {
            return Err(EvergreenError::ResponseSize);
        }
        writer
            .write_all(&buffer[..read as usize])
            .map_err(EvergreenError::File)?;
    }
}

fn verify(path: &Path, guard: &File) -> Result<(), EvergreenError> {
    let path: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    let mut subject = WINTRUST_FILE_INFO {
        cbStruct: size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: path.as_ptr(),
        hFile: guard.as_raw_handle(),
        ..Default::default()
    };
    let mut trust = WINTRUST_DATA {
        cbStruct: size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: WTD_REVOKE_WHOLECHAIN,
        dwUnionChoice: WTD_CHOICE_FILE,
        Anonymous: WINTRUST_DATA_0 {
            pFile: &mut subject,
        },
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT | WTD_DISABLE_MD2_MD4,
        dwUIContext: WTD_UICONTEXT_INSTALL,
        ..Default::default()
    };
    // SAFETY: the path, read handle and structures remain valid until the OS state is closed.
    unsafe {
        let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        let status = WinVerifyTrustEx(null_mut(), &mut action, &mut trust);
        let result = if status != 0 {
            Err(EvergreenError::Trust(status))
        } else if microsoft_signer(&trust) {
            Ok(())
        } else {
            Err(EvergreenError::Publisher)
        };
        trust.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrustEx(null_mut(), &mut action, &mut trust);
        result
    }
}

unsafe fn microsoft_signer(trust: &WINTRUST_DATA) -> bool {
    let state = WTHelperProvDataFromStateData(trust.hWVTStateData);
    if state.is_null() {
        return false;
    }
    let signer = WTHelperGetProvSignerFromChain(state, 0, 0, 0);
    let Some(signer_info) = signer.as_ref() else {
        return false;
    };
    if signer_info.dwError != 0 || signer_info.csCertChain < 2 {
        return false;
    }
    let Some(leaf) = WTHelperGetProvCertFromChain(signer, 0).as_ref() else {
        return false;
    };
    let Some(issuer) = WTHelperGetProvCertFromChain(signer, 1).as_ref() else {
        return false;
    };
    let Some(issuer_certificate) = issuer.pCert.as_ref() else {
        return false;
    };
    if leaf.pCert.is_null() || leaf.dwError != 0 || issuer.dwError != 0 {
        return false;
    }
    let mut observed = [0u16; 64];
    let count = CertGetNameStringW(
        leaf.pCert,
        CERT_NAME_ATTR_TYPE,
        0,
        szOID_COMMON_NAME.cast(),
        observed.as_mut_ptr(),
        observed.len() as u32,
    );
    if count == 0
        || observed.get(..count as usize) != Some(wide("Microsoft Corporation").as_slice())
    {
        return false;
    }
    let mut digest = [0u8; 64];
    let mut len = digest.len() as u32;
    if CryptHashToBeSigned(
        0,
        issuer_certificate.dwCertEncodingType,
        issuer_certificate.pbCertEncoded,
        issuer_certificate.cbCertEncoded,
        digest.as_mut_ptr(),
        &mut len,
    ) == 0
    {
        return false;
    }
    digest.get(..len as usize).is_some_and(issuer_allowed)
}

fn issuer_allowed(digest: &[u8]) -> bool {
    // TBS hashes published by Microsoft in KB5061682. Use the actual verified
    // certificate, not a subject name that another trusted CA could reproduce.
    const CODE_SIGNING_2011: [u8; 32] =
        hex(*b"F6F717A43AD9ABDDC8CEFDDE1C505462535E7D1307E630F9544A2D14FE8BF26E");
    const CODE_SIGNING_2024: [u8; 48] = hex(*b"B52C1E712CF71D080614DDF95F8258BE0738C0722BD8A55F0AF4361BACEE35B6D73DCACB1B9DE10B5FD28508A3A50EAE");
    digest == CODE_SIGNING_2011 || digest == CODE_SIGNING_2024
}

const fn hex<const N: usize, const M: usize>(text: [u8; N]) -> [u8; M] {
    const fn digit(ch: u8) -> u8 {
        match ch {
            b'0'..=b'9' => ch - b'0',
            b'A'..=b'F' => ch - b'A' + 10,
            _ => panic!("invalid hex"),
        }
    }
    assert!(N == 2 * M);
    let mut bytes = [0; M];
    let mut i = 0;
    while i < M {
        bytes[i] = digit(text[2 * i]) << 4 | digit(text[2 * i + 1]);
        i += 1;
    }
    bytes
}

#[cfg(test)]
mod tests {
    use super::*;

    const CDN: &str = "https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/63f5c9e2-3ccf-47c3-88cc-36a62477a1c5/MicrosoftEdgeWebview2Setup.exe";

    #[test]
    fn limits_redirects_to_the_official_https_object() {
        assert!(trusted_url(BOOTSTRAPPER).is_some());
        assert!(trusted_url(CDN).is_some());
        assert!(trusted_url(&format!("{CDN}?cache=1")).is_some());
        for invalid in [
            CDN.replace("https://", "http://"),
            CDN.replace(".com/", ".com.example/"),
            CDN.replace(".com/", ".com:80/"),
            CDN.replace(".com/", ".com@localhost/"),
            CDN.replace("/files/", "/files/../"),
            CDN.replace(".exe", ".dll"),
            CDN.replace(".exe", ".exe#ignored"),
            format!("{CDN}?{}", "a".repeat(2_049)),
        ] {
            assert!(trusted_url(&invalid).is_none(), "{invalid}");
        }
    }

    #[test]
    fn limits_verified_issuer_to_microsoft_code_signing_pcas() {
        assert!(issuer_allowed(&hex::<96, 48>(*b"B52C1E712CF71D080614DDF95F8258BE0738C0722BD8A55F0AF4361BACEE35B6D73DCACB1B9DE10B5FD28508A3A50EAE")));
        assert!(!issuer_allowed(&[0; 48]));
        assert!(!issuer_allowed(&[]));
    }

    #[test]
    fn refuses_relative_remote_and_device_staging_paths() {
        for path in [
            "relative",
            r"C:relative",
            r"\\localhost\fixture",
            r"\\?\C:\fixture",
            r"\\.\C:\fixture",
        ] {
            assert!(matches!(
                lock_staging_directory(Path::new(path)),
                Err(EvergreenError::UnsafeStage)
            ));
        }
    }

    #[test]
    #[ignore = "requires an isolated caller-owned staging directory"]
    fn holds_ancestor_directories_against_rename() {
        let directory = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_STAGE").unwrap());
        let ancestor = directory.join("owner");
        let leaf = ancestor.join("stage");
        let renamed = directory.join("renamed");
        fs::create_dir(&ancestor).unwrap();
        fs::create_dir(&leaf).unwrap();
        let locks = lock_staging_directory(&leaf).unwrap();
        assert!(fs::rename(&ancestor, &renamed).is_err());
        drop(locks);
        fs::rename(&ancestor, &renamed).unwrap();
        fs::remove_dir(renamed.join("stage")).unwrap();
        fs::remove_dir(renamed).unwrap();
    }

    #[test]
    #[ignore = "requires an isolated caller-owned staging directory"]
    fn failed_transfer_discards_only_its_own_file() {
        let directory = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_STAGE").unwrap());
        let path = directory.join("MicrosoftEdgeWebview2Setup.exe");
        assert!(!path.exists());
        let offline = stage_with(&directory, |file| {
            file.write_all(b"partial").unwrap();
            Err(EvergreenError::Network(io::Error::other("offline")))
        });
        assert!(matches!(offline, Err(EvergreenError::Network(_))));
        assert!(!path.exists());
        let unsigned = stage_with(&directory, |file| {
            file.write_all(b"not signed").unwrap();
            Ok(())
        });
        assert!(matches!(unsigned, Err(EvergreenError::Trust(_))));
        assert!(!path.exists());
        let mut existing = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&path)
            .unwrap();
        existing.write_all(b"keep").unwrap();
        drop(existing);
        assert!(matches!(
            stage_with(&directory, |_| panic!("unexpected transfer")),
            Err(EvergreenError::File(_))
        ));
        assert_eq!(fs::read(&path).unwrap(), b"keep");
        fs::remove_file(path).unwrap();
    }

    #[test]
    #[ignore = "requires a cached Microsoft bootstrapper and an isolated staging directory"]
    fn verifies_cached_bootstrapper_and_holds_its_read_guard() {
        let directory = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_STAGE").unwrap());
        let source = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_BINARY").unwrap());
        let staged = stage_with(&directory, |writer| {
            io::copy(&mut File::open(&source).unwrap(), writer).unwrap();
            Ok(())
        })
        .unwrap();
        assert!(staged.path().is_file());
        assert!(OpenOptions::new().write(true).open(staged.path()).is_err());
        let path = staged.path().to_owned();
        assert!(fs::remove_file(&path).is_err());
        drop(staged);
        assert!(!path.exists());

        let mut bytes = fs::read(source).unwrap();
        bytes[4_096] ^= 1;
        let tampered = stage_with(&directory, |writer| {
            writer.write_all(&bytes).unwrap();
            Ok(())
        });
        assert!(matches!(tampered, Err(EvergreenError::Trust(_))));
        assert!(!path.exists());
    }

    #[test]
    #[ignore = "downloads the official bootstrapper into an isolated fixture directory without running it"]
    fn downloads_and_verifies_without_running_the_bootstrapper() {
        let directory = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_STAGE").unwrap());
        let staged = stage_bootstrapper(&directory).unwrap();
        let path = staged.path().to_owned();
        assert!(path.is_file());
        drop(staged);
        assert!(!path.exists());
    }
}
