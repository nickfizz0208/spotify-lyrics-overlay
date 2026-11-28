using System;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal sealed class WindowsHttpResponse : IDisposable
{
    private const int AutomaticProxy = 4;
    private const int SecureRequest = 0x00800000;
    private const int DisableFeature = 63;
    private const int DisableCookiesAndRedirects = 1 | 2;
    private const int MissingHeader = 12150;
    private readonly InternetHandle session, connection, request;

    internal WindowsHttpResponse(Uri uri, string agent, string accept, int timeoutMilliseconds)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new ArgumentException("Only standard HTTPS endpoints are allowed.", "uri");

        try
        {
            session = WinHttpOpen(agent, AutomaticProxy, null, null, 0);
            Ensure(!session.IsInvalid);
            int timeout = timeoutMilliseconds;
            Ensure(WinHttpSetTimeouts(session, timeout, timeout, timeout, timeout));

            connection = WinHttpConnect(session, uri.Host, (ushort)uri.Port, 0);
            Ensure(!connection.IsInvalid);
            request = WinHttpOpenRequest(connection, "GET", uri.PathAndQuery, null, null, IntPtr.Zero, SecureRequest);
            Ensure(!request.IsInvalid);

            // Callers validate redirects themselves. Keep Windows proxy and
            // certificate policy, and do not send browser or app cookies.
            int disabled = DisableCookiesAndRedirects;
            Ensure(WinHttpSetOption(request, DisableFeature, ref disabled, sizeof(int)));
            string headers = "Accept: " + accept + "\r\n";
            Ensure(WinHttpSendRequest(request, headers, headers.Length, IntPtr.Zero, 0, 0, IntPtr.Zero));
            Ensure(WinHttpReceiveResponse(request, IntPtr.Zero));
            StatusCode = (HttpStatusCode)int.Parse(Header(19), CultureInfo.InvariantCulture);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal HttpStatusCode StatusCode { get; private set; }
    internal string Location { get { return Header(33); } }
    internal string RetryAfter { get { return Header(32); } }
    internal long ContentLength
    {
        get
        {
            long length;
            return long.TryParse(Header(5), NumberStyles.None, CultureInfo.InvariantCulture, out length) ? length : -1;
        }
    }

    internal int Read(byte[] buffer)
    {
        int bytesRead;
        Ensure(WinHttpReadData(request, buffer, buffer.Length, out bytesRead));
        return bytesRead;
    }

    internal void EnsureSuccess()
    {
        if (StatusCode != HttpStatusCode.OK) throw new RequestStatusException(StatusCode, RetryAfter);
    }

    private string Header(int header)
    {
        var buffer = new StringBuilder(16384);
        int bytes = buffer.Capacity * sizeof(char);
        if (WinHttpQueryHeaders(request, header, null, buffer, ref bytes, IntPtr.Zero)) return buffer.ToString();
        int error = Marshal.GetLastWin32Error();
        if (error == MissingHeader) return null;
        throw NetworkError(error);
    }

    private static void Ensure(bool success)
    {
        if (!success) throw NetworkError(Marshal.GetLastWin32Error());
    }

    private static WebException NetworkError(int code)
    {
        WebExceptionStatus status;
        switch (code)
        {
            case 12002: status = WebExceptionStatus.Timeout; break;
            case 12007: status = WebExceptionStatus.NameResolutionFailure; break;
            case 12029: status = WebExceptionStatus.ConnectFailure; break;
            case 12030: status = WebExceptionStatus.ConnectionClosed; break;
            case 12037:
            case 12038:
            case 12045:
            case 12169:
            case 12175: status = WebExceptionStatus.TrustFailure; break;
            case 12157: status = WebExceptionStatus.SecureChannelFailure; break;
            default: status = WebExceptionStatus.UnknownError; break;
        }
        return new WebException("Windows HTTP " + code, new Win32Exception(code), status, null);
    }

    public void Dispose()
    {
        if (request != null) request.Dispose();
        if (connection != null) connection.Dispose();
        if (session != null) session.Dispose();
    }

    private sealed class InternetHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private InternetHandle() : base(true) { }
        protected override bool ReleaseHandle() { return WinHttpCloseHandle(handle); }
    }

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern InternetHandle WinHttpOpen(string agent, int access, string proxy, string bypass, int flags);
    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetTimeouts(InternetHandle session, int resolve, int connect, int send, int receive);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern InternetHandle WinHttpConnect(InternetHandle session, string host, ushort port, int reserved);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern InternetHandle WinHttpOpenRequest(InternetHandle connection, string method, string path,
        string version, string referrer, IntPtr accept, int flags);
    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetOption(InternetHandle request, int option, ref int value, int length);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool WinHttpSendRequest(InternetHandle request, string headers, int length,
        IntPtr optional, int optionalLength, int totalLength, IntPtr context);
    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpReceiveResponse(InternetHandle request, IntPtr reserved);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool WinHttpQueryHeaders(InternetHandle request, int level, string name,
        StringBuilder buffer, ref int size, IntPtr index);
    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpReadData(InternetHandle request, [Out] byte[] buffer, int length, out int read);
    [DllImport("winhttp.dll")]
    private static extern bool WinHttpCloseHandle(IntPtr handle);
}

internal sealed class RequestStatusException : WebException
{
    internal readonly HttpStatusCode StatusCode;
    internal readonly string RetryAfter;

    internal RequestStatusException(HttpStatusCode statusCode, string retryAfter)
        : base("HTTP " + (int)statusCode, WebExceptionStatus.ProtocolError)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
}
