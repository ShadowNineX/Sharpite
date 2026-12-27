using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

/// <summary>Controls when a webview cookie can be sent in cross-site requests.</summary>
public enum WebViewCookieSameSite
{
    /// <summary>Use the system webview's default policy.</summary>
    Default,
    /// <summary>Permit cross-site requests subject to the webview's secure-cookie rules.</summary>
    None,
    /// <summary>Permit the limited cross-site use defined by SameSite Lax.</summary>
    Lax,
    /// <summary>Restrict use to same-site requests.</summary>
    Strict
}

/// <summary>A cookie in an application webview profile.</summary>
/// <param name="Name">Cookie name.</param>
/// <param name="Value">Cookie value. Treat this as sensitive.</param>
/// <param name="Domain">Cookie domain, including the leading dot for a domain cookie when reported by the webview.</param>
/// <param name="Path">Cookie path.</param>
/// <param name="Expires">Expiration time, or null for a session cookie.</param>
/// <param name="Secure">Whether the cookie is restricted to secure transport.</param>
/// <param name="HttpOnly">Whether page scripts are denied access to the cookie.</param>
/// <param name="SameSite">Cookie SameSite setting.</param>
public sealed record WebViewCookie(string Name, string Value, string Domain, string Path = "/",
    DateTimeOffset? Expires = null, bool Secure = false, bool HttpOnly = false,
    WebViewCookieSameSite SameSite = WebViewCookieSameSite.Default)
{
    /// <summary>Returns a description without cookie data.</summary>
    public override string ToString() => nameof(WebViewCookie);
}

public sealed partial class Window
{
    /// <summary>Lists cookies, including HTTP-only cookies, in this window's system webview profile.</summary>
    /// <param name="url">An absolute HTTP or HTTPS URL to filter by, or null to list the entire profile.</param>
    /// <param name="cancellationToken">Cancels the caller's wait.</param>
    /// <returns>A snapshot of matching cookies from this window's profile.</returns>
    /// <remarks>This is a trusted host API. Other windows that share the same profile also share its cookies.</remarks>
    public Task<IReadOnlyList<WebViewCookie>> GetWebViewCookiesAsync(Uri? url = null, CancellationToken cancellationToken = default)
    {
        if (url is not null && (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.Host.Length == 0))
            throw new ArgumentException("Supply an absolute HTTP or HTTPS URL without credentials.", nameof(url));
        return UseProfileCookiesAsync(ProfileCookieOperation.Read, url?.AbsoluteUri, null, cancellationToken);
    }

    /// <summary>Creates or replaces a cookie in this window's system webview profile.</summary>
    /// <param name="cookie">Cookie attributes, including its name, domain and path.</param>
    /// <param name="cancellationToken">Cancels the caller's wait. A submitted change may still finish.</param>
    /// <returns>A task completed after the system webview processes the change.</returns>
    public Task SetWebViewCookieAsync(WebViewCookie cookie, CancellationToken cancellationToken = default) =>
        UseProfileCookiesAsync(ProfileCookieOperation.Write, null, NormalizeCookie(cookie), cancellationToken);

    /// <summary>Removes the cookie with the specified name, domain and path from this window's profile.</summary>
    /// <param name="name">Cookie name.</param>
    /// <param name="domain">Cookie domain, with the same leading dot as the stored cookie if present.</param>
    /// <param name="path">Cookie path.</param>
    /// <param name="cancellationToken">Cancels the caller's wait. A submitted change may still finish.</param>
    /// <returns>A task completed after the system webview processes the request.</returns>
    public Task DeleteWebViewCookieAsync(string name, string domain, string path = "/", CancellationToken cancellationToken = default) =>
        DeleteProfileCookieAsync(NormalizeCookie(new(name, "", domain, path)), cancellationToken);

    private async Task DeleteProfileCookieAsync(WebViewCookie target, CancellationToken cancellationToken)
    {
        await UseProfileCookiesAsync(ProfileCookieOperation.Delete, null, target, cancellationToken).ConfigureAwait(false);
        if (!Native.Windows) return;

        // A successful WebView2 deletion request can precede the update to the browser's cookie store.
        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        confirmation.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while ((await GetWebViewCookiesAsync(cancellationToken: confirmation.Token).ConfigureAwait(false))
                .Any(c => c.Name == target.Name && c.Path == target.Path &&
                    string.Equals(c.Domain, target.Domain, StringComparison.OrdinalIgnoreCase)))
                await Task.Delay(50, confirmation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (confirmation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("WebView2 did not confirm the requested cookie deletion.", ex);
        }
    }

    private static WebViewCookie NormalizeCookie(WebViewCookie cookie)
    {
        ArgumentNullException.ThrowIfNull(cookie);
        ArgumentNullException.ThrowIfNull(cookie.Value);
        ArgumentException.ThrowIfNullOrEmpty(cookie.Name);
        ArgumentException.ThrowIfNullOrEmpty(cookie.Domain);
        ArgumentException.ThrowIfNullOrEmpty(cookie.Path);
        if (cookie.Name.Length > 4096 || cookie.Name.Any(c => c is < '!' or > '~' || "()<>@,;:\\\"/[]?={}".Contains(c)))
            throw new ArgumentException("The cookie name is not an HTTP token.", nameof(cookie));
        if (cookie.Value.Length > 4096 || cookie.Value.Any(c => c is < '!' or > '~' or '"' or ',' or ';' or '\\'))
            throw new ArgumentException("The cookie value contains an unsupported character.", nameof(cookie));
        if (cookie.Path[0] != '/' || cookie.Path.Length > 4096 || cookie.Path.Any(c => char.IsControl(c) || c == ';'))
            throw new ArgumentException("The cookie path must begin with a slash and contain no control characters or separators.", nameof(cookie));
        if (!Enum.IsDefined(cookie.SameSite)) throw new ArgumentOutOfRangeException(nameof(cookie));
        if (cookie.SameSite == WebViewCookieSameSite.None && !cookie.Secure)
            throw new ArgumentException("SameSite None requires a secure cookie.", nameof(cookie));

        string prefix = cookie.Domain[0] == '.' ? "." : "";
        string domain = cookie.Domain[prefix.Length..];
        if (domain.Length == 0 || domain[^1] == '.' || domain.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("Supply a valid cookie domain.", nameof(cookie));
        if (Uri.CheckHostName(domain) == UriHostNameType.Dns)
            domain = new IdnMapping().GetAscii(domain);
        if (Uri.CheckHostName(domain) == UriHostNameType.Unknown || domain.Length > 253 || domain.Contains('%'))
            throw new ArgumentException("Supply a valid cookie domain.", nameof(cookie));
        return cookie with { Domain = prefix + domain.ToLowerInvariant() };
    }

    private async Task<IReadOnlyList<WebViewCookie>> UseProfileCookiesAsync(ProfileCookieOperation operation,
        string? url, WebViewCookie? cookie, CancellationToken cancellationToken)
    {
        if (app.Backend != WebViewBackend.System || !(Native.Windows || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
            throw new PlatformNotSupportedException("Profile cookies require a desktop system webview.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(app.StoppedToken, cancellationToken);
        void OnClosed()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        try
        {
            var pending = await app.OnUiAsync(() =>
            {
                lifetime.Token.ThrowIfCancellationRequested();
                Closed += OnClosed;
                return Native.UseProfileCookiesAsync(Id, operation, url, cookie, lifetime.Token);
            }).ConfigureAwait(false);
            return await pending.ConfigureAwait(false);
        }
        finally { Closed -= OnClosed; }
    }
}

internal enum ProfileCookieOperation { Read = 1, Write, Delete }

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeProfileCookie
    {
        internal nint Name, Value, Domain, Path;
        internal long Expires;
        internal int Secure, HttpOnly, SameSite;
    }

    private sealed class CookieRequest
    {
        internal List<WebViewCookie> Cookies { get; } = [];
        internal TaskCompletionSource<IReadOnlyList<WebViewCookie>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static long nextCookieTicket;
    private static readonly ConcurrentDictionary<long, CookieRequest> pendingCookies = new();

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int sp_webview_cookies(int id, ProfileCookieOperation operation, string? url, // sonda-ignore: cs/unsafe-code -- The native adapter copies input before returning and uses a static reply callback.
        NativeProfileCookie* cookie, long ticket, delegate* unmanaged[Cdecl]<long, NativeProfileCookie*, int, int> reply);

    internal static async Task<IReadOnlyList<WebViewCookie>> UseProfileCookiesAsync(int id, ProfileCookieOperation operation,
        string? url, WebViewCookie? cookie, CancellationToken stopped)
    {
        var ticket = Interlocked.Increment(ref nextCookieTicket);
        var request = new CookieRequest();
        if (!pendingCookies.TryAdd(ticket, request)) throw new InvalidOperationException("Duplicate webview cookie request.");
        try
        {
            stopped.ThrowIfCancellationRequested();
            if (StartProfileCookies(id, operation, url, cookie, ticket) == 0)
                throw new PlatformNotSupportedException("The webview could not start this profile cookie operation.");
            return await request.Completion.Task.WaitAsync(TimeSpan.FromMinutes(2), stopped).ConfigureAwait(false);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support profile cookies.", ex);
        }
        finally { pendingCookies.TryRemove(ticket, out _); }
    }

    private static unsafe int StartProfileCookies(int id, ProfileCookieOperation operation, string? url, WebViewCookie? cookie, long ticket) // sonda-ignore: cs/unsafe-code -- Pin UTF-8 bytes only while the native adapter copies them.
    {
        if (cookie is null) return sp_webview_cookies(id, operation, url, null, ticket, &OnProfileCookie);
        fixed (byte* name = Encoding.UTF8.GetBytes(cookie.Name + '\0'), value = Encoding.UTF8.GetBytes(cookie.Value + '\0'),
            domain = Encoding.UTF8.GetBytes(cookie.Domain + '\0'), path = Encoding.UTF8.GetBytes(cookie.Path + '\0'))
        {
            var native = new NativeProfileCookie { Name = (nint)name, Value = (nint)value, Domain = (nint)domain, Path = (nint)path,
                Expires = cookie.Expires?.ToUnixTimeSeconds() ?? long.MinValue, Secure = cookie.Secure ? 1 : 0,
                HttpOnly = cookie.HttpOnly ? 1 : 0, SameSite = (int)cookie.SameSite };
            return sp_webview_cookies(id, operation, url, &native, ticket, &OnProfileCookie);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnProfileCookie(long ticket, NativeProfileCookie* cookie, int result) // sonda-ignore: cs/unsafe-code -- Copy the native record and strings during the callback.
    {
        if (!pendingCookies.TryGetValue(ticket, out var request)) return 0;
        lock (request)
        {
            if (request.Completion.Task.IsCompleted) return 0;
            try
            {
                Marshal.ThrowExceptionForHR(result);
                if (cookie is null)
                    request.Completion.TrySetResult(request.Cookies.ToArray());
                else
                    request.Cookies.Add(new WebViewCookie(ReadCookieString(cookie->Name), ReadCookieString(cookie->Value),
                        ReadCookieString(cookie->Domain), ReadCookieString(cookie->Path),
                        cookie->Expires == long.MinValue ? null : DateTimeOffset.FromUnixTimeSeconds(cookie->Expires),
                        cookie->Secure != 0, cookie->HttpOnly != 0, (WebViewCookieSameSite)cookie->SameSite));
                return 1;
            }
            catch (Exception ex)
            {
                request.Completion.TrySetException(new InvalidOperationException("The webview profile cookie operation failed.", ex));
                return 0;
            }
        }
    }

    private static string ReadCookieString(nint text) =>
        Marshal.PtrToStringUTF8(text) ?? throw new InvalidOperationException("The webview returned incomplete cookie data.");
}
