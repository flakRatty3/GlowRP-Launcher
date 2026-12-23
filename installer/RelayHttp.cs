using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace FO4Relay
{
    // The launcher's only HTTP client: a plain socket per request, no .NET HTTP stack.
    //
    // Why not WebClient / HttpWebRequest: the first request through .NET's HTTP stack
    // sets up system-proxy auto-detection and its network-change watcher, which loads
    // winhttp / rasapi32 / dhcpcsvc / iphlpapi and walks every network adapter on the
    // PC. Scanners tag that "checks-network-adapters". The launcher only ever talks to
    // the relay (http://<ip>:7780), to a download mirror (https, optional) and to
    // https://glowrp.online/status.json, so a direct socket is all it needs. Failures
    // are thrown as WebException, the type the callers already treat as "relay not
    // reachable".
    //
    // 2026-12-04 (downloads): GetFile() adds what the parallel downloader needs:
    //   * a Session = one kept-alive connection per worker (reused only when the server
    //     answered keep-alive and the body was read to its end; otherwise closed),
    //   * Accept-Encoding: gzip on request, and gzip decoding when the answer says so,
    //   * the sha256 of the bytes written, computed while they are written.
    // Plain requests (GetString / GetToFile / Post) still send "Connection: close" as before.
    static class RelayHttp
    {
        const string UserAgent = "FO4RelayLauncher";
        const int ConnectTimeoutMs = 15000;

        public static string GetString(string url, int timeoutMs = 100000)
        {
            using (var ms = new MemoryStream())
            {
                Get(url, ms, null, timeoutMs);
                byte[] b = ms.ToArray();
                int skip = (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) ? 3 : 0;
                return Encoding.UTF8.GetString(b, skip, b.Length - skip);
            }
        }

        // onChunk(bytes in this chunk, bytes so far, expected total or -1).
        public static void GetToFile(string url, string localPath, Action<int, long, long> onChunk)
        {
            using (var dst = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                Get(url, dst, onChunk, 100000);
        }

        public static string Post(string url, byte[] data, string headerName, string headerValue)
        {
            using (var c = Open("POST", url, data, headerName, headerValue, 100000))
            using (var body = new MemoryStream())
            {
                var buffer = new byte[1024];
                int read;
                while ((read = c.Body.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (body.Length + read > 4096) throw new IOException("upload reply too large");
                    body.Write(buffer, 0, read);
                }
                if (!c.Body.Complete) throw new IOException("incomplete upload reply");
                return Encoding.UTF8.GetString(body.ToArray());
            }
        }

        // One worker's connection. Not thread-safe: one Session per thread.
        public sealed class Session : IDisposable
        {
            Conn _idle;

            internal Conn Take(string key)
            {
                Conn c = _idle;
                _idle = null;
                if (c != null && c.Key == key && !c.Dead) return c;
                if (c != null) c.Dispose();
                return null;
            }

            internal void Give(Conn c)
            {
                if (_idle != null) _idle.Dispose();
                _idle = c;
            }

            public void Dispose()
            {
                if (_idle != null) _idle.Dispose();
                _idle = null;
            }
        }

        // Downloads one file: decoded bytes are written to localPath and hashed while they are written.
        // acceptGzip: ask for gzip (the body is decoded when the answer says Content-Encoding: gzip).
        // gzBody: the object IS a gzip file (download mirror z/ objects): decode it, and refuse any Content-Encoding.
        // onBytes(n) gets the decoded bytes of each piece (the progress meter). Returns the sha256 hex of the file.
        // Throws WebException (HTTP status / connect) or IOException (cut off, bad encoding).
        public static string GetFile(string url, string localPath, Session sess, bool acceptGzip, bool gzBody,
                                     Action<int> onBytes)
        {
            bool keep = sess != null;
            Conn c = Request(sess, url, keep, acceptGzip && !gzBody);
            try
            {
                string ce = c.ContentEncoding;
                if (gzBody && ce.Length > 0)
                    throw new IOException("mirror object carries a Content-Encoding (" + ce + ")");
                if (ce.Length > 0 && ce != "gzip")
                    throw new IOException("unsupported Content-Encoding " + ce);
                bool gz = gzBody || ce == "gzip";

                string hex;
                var buf = new byte[1 << 16];
                using (var h = SHA256.Create())
                using (var dst = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    if (gz)
                    {
                        using (var gzs = new GZipStream(c.Body, CompressionMode.Decompress, true))
                            Pump(gzs, dst, h, buf, onBytes);
                        // the decoder can stop before the last wire bytes: read the rest so the socket is clean
                        while (c.Body.Read(buf, 0, buf.Length) > 0) { }
                    }
                    else
                    {
                        Pump(c.Body, dst, h, buf, onBytes);
                    }
                    // a framed body (Content-Length or chunked) must be whole; a body that ends with the socket is accepted
                    if (c.Framed && !c.Body.Complete) throw new IOException("download cut off");
                    h.TransformFinalBlock(new byte[0], 0, 0);
                    hex = BitConverter.ToString(h.Hash).Replace("-", "").ToLowerInvariant();
                }
                if (keep && c.KeepOk && sess != null) sess.Give(c);
                else c.Dispose();
                return hex;
            }
            catch (SocketException ex) { c.Dispose(); throw Fail("The connection to the server was lost", ex); }
            catch (Exception) { c.Dispose(); throw; }
        }

        static void Pump(Stream src, Stream dst, HashAlgorithm h, byte[] buf, Action<int> onBytes)
        {
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
                h.TransformBlock(buf, 0, n, null, 0);
                if (onBytes != null) onBytes(n);
            }
        }

        static void Get(string url, Stream dst, Action<int, long, long> onChunk, int timeoutMs)
        {
            using (var c = Open("GET", url, null, null, null, timeoutMs))
            {
                try
                {
                    var buf = new byte[1 << 16];
                    long got = 0;
                    int n;
                    while ((n = c.Body.Read(buf, 0, buf.Length)) > 0)
                    {
                        dst.Write(buf, 0, n);
                        got += n;
                        if (onChunk != null) onChunk(n, got, c.Length);
                    }
                    if (c.Length >= 0 && got != c.Length)
                        throw new IOException(string.Format("download cut off ({0} of {1} bytes)", got, c.Length));
                }
                catch (SocketException ex) { throw Fail("The connection to the server was lost", ex); }
            }
        }

        internal sealed class Conn : IDisposable
        {
            public string Key;
            public TcpClient Tcp;
            public Stream Stream;          // plain or TLS, under the buffer
            public BufferedStream Buf;
            public BodyStream Body;
            public long Length = -1;
            public bool KeepOk;            // the server keeps this socket open after the body
            public bool Framed;            // the body length is known (Content-Length or chunked)
            public bool Dead;
            public string ContentEncoding = "";
            public void Dispose()
            {
                Dead = true;
                try { if (Body != null) Body.Dispose(); } catch { }
                try { if (Buf != null) Buf.Dispose(); } catch { }
                try { if (Stream != null) Stream.Dispose(); } catch { }
                try { if (Tcp != null) Tcp.Close(); } catch { }
            }
        }

        static WebException Fail(string msg, Exception inner)
        {
            return new WebException(msg, inner, WebExceptionStatus.ConnectFailure, null);
        }

        static Conn Connect(Uri u, int timeoutMs)
        {
            bool tls = u.Scheme == "https";
            var conn = new Conn { Key = u.Scheme + "://" + u.Host + ":" + u.Port };
            try
            {
                conn.Tcp = new TcpClient();
                var ar = conn.Tcp.BeginConnect(u.Host, u.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
                    throw new TimeoutException("connect timed out");
                conn.Tcp.EndConnect(ar);
                conn.Tcp.ReceiveTimeout = timeoutMs;
                conn.Tcp.SendTimeout = timeoutMs;

                Stream s = conn.Tcp.GetStream();
                if (tls)
                {
                    var ssl = new SslStream(s, false);
                    ssl.AuthenticateAsClient(u.Host, null, (SslProtocols)3072 /* TLS 1.2 */, false);
                    s = ssl;
                }
                conn.Stream = s;
                conn.Buf = new BufferedStream(s, 1 << 16);
                return conn;
            }
            catch (WebException) { conn.Dispose(); throw; }
            catch (Exception ex)
            {
                conn.Dispose();
                throw Fail("Unable to connect to the remote server", ex);
            }
        }

        static void SendRequest(Conn conn, Uri u, string method, byte[] payload, string headerName, string headerValue,
                                bool keepAlive, bool acceptGzip)
        {
            var head = new StringBuilder();
            head.Append(method).Append(' ').Append(u.PathAndQuery).Append(" HTTP/1.1\r\n");
            head.Append("Host: ").Append(u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port).Append("\r\n");
            head.Append("User-Agent: ").Append(UserAgent).Append("\r\n");
            head.Append("Accept: */*\r\n");
            if (acceptGzip) head.Append("Accept-Encoding: gzip\r\n");
            if (headerName != null) head.Append(headerName).Append(": ").Append(headerValue).Append("\r\n");
            if (payload != null) head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
            head.Append(keepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(head.ToString());
            conn.Stream.Write(hb, 0, hb.Length);
            if (payload != null) conn.Stream.Write(payload, 0, payload.Length);
            conn.Stream.Flush();
        }

        // Reads the status line and headers; throws WebException for a non-2xx answer.
        static void ReadHead(Conn conn, bool asked)
        {
            string status = ReadLine(conn.Buf);
            // "HTTP/1.x 200 OK"
            string[] sp = status.Split(new[] { ' ' }, 3);
            int code;
            if (sp.Length < 2 || !sp[0].StartsWith("HTTP/") || !int.TryParse(sp[1], out code))
                throw new IOException("not an HTTP reply");
            bool http11 = sp[0] == "HTTP/1.1";
            bool chunked = false, closeHdr = false, keepHdr = false;
            conn.Length = -1;
            conn.ContentEncoding = "";
            for (;;)
            {
                string line = ReadLine(conn.Buf);
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line.Substring(0, colon).Trim();
                string val = line.Substring(colon + 1).Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    long len;
                    if (long.TryParse(val, out len)) conn.Length = len;
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    chunked = val.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                else if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                    conn.ContentEncoding = val.ToLowerInvariant();
                else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0) closeHdr = true;
                    if (val.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0) keepHdr = true;
                }
            }
            if (code < 200 || code > 299)
                throw new WebException(string.Format("The remote server returned an error: ({0}) {1}.",
                    code, sp.Length > 2 ? sp[2] : ""), null, WebExceptionStatus.ProtocolError, null);
            if (chunked) conn.Length = -1;
            conn.Framed = chunked || conn.Length >= 0;
            // a kept connection needs a framed body (Content-Length) and a server that keeps it open
            conn.KeepOk = asked && !chunked && conn.Length >= 0 && !closeHdr && (http11 || keepHdr);
            conn.Body = new BodyStream(conn.Buf, chunked, conn.Length);
        }

        // Opens a request on the session's idle connection when it is for the same host, else a new one. A kept
        // connection that fails before its answer is retried once on a new connection.
        static Conn Request(Session sess, string url, bool keepAlive, bool acceptGzip)
        {
            var u = new Uri(url);
            string key = u.Scheme + "://" + u.Host + ":" + u.Port;
            Conn c = sess != null ? sess.Take(key) : null;
            bool reused = c != null;
            if (c == null) c = Connect(u, 100000);
            try
            {
                SendRequest(c, u, "GET", null, null, null, keepAlive, acceptGzip);
                ReadHead(c, keepAlive);
                return c;
            }
            catch (Exception ex)
            {
                c.Dispose();
                if (!reused || ex is WebException) throw;
            }
            c = Connect(u, 100000);
            try
            {
                SendRequest(c, u, "GET", null, null, null, keepAlive, acceptGzip);
                ReadHead(c, keepAlive);
                return c;
            }
            catch (WebException) { c.Dispose(); throw; }
            catch (Exception ex)
            {
                c.Dispose();
                throw Fail("Unable to connect to the remote server", ex);
            }
        }

        static Conn Open(string method, string url, byte[] payload, string headerName, string headerValue, int timeoutMs)
        {
            var u = new Uri(url);
            Conn conn = Connect(u, timeoutMs);
            try
            {
                SendRequest(conn, u, method, payload, headerName, headerValue, false, false);
                ReadHead(conn, false);
                return conn;
            }
            catch (WebException) { conn.Dispose(); throw; }
            catch (Exception ex)
            {
                conn.Dispose();
                throw Fail("Unable to connect to the remote server", ex);
            }
        }

        static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            for (;;)
            {
                int b = s.ReadByte();
                if (b < 0) { if (sb.Length == 0) throw new EndOfStreamException("server closed the connection"); break; }
                if (b == '\n') break;
                if (b != '\r') sb.Append((char)b);
                if (sb.Length > 16384) throw new IOException("header line too long");
            }
            return sb.ToString();
        }

        // The reply body: Content-Length bytes, or chunks, or everything until the server closes the connection.
        // Complete = the whole framed body was read (only then may the connection be kept).
        internal sealed class BodyStream : Stream
        {
            readonly Stream _s;
            readonly bool _chunked;
            readonly bool _framed;
            long _left;          // bytes left in the body / in the current chunk; -1 = until close
            bool _done;

            public BodyStream(Stream s, bool chunked, long length)
            {
                _s = s; _chunked = chunked;
                _framed = chunked || length >= 0;
                _left = chunked ? 0 : length;
            }

            public bool Complete
            {
                get { return _framed && _done && (_chunked || _left == 0); }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_done || count == 0) return 0;
                if (_chunked && _left == 0)
                {
                    string line = ReadLine(_s);
                    if (line.Length == 0) line = ReadLine(_s);     // CRLF that ends the previous chunk
                    int semi = line.IndexOf(';');
                    if (semi >= 0) line = line.Substring(0, semi);
                    _left = Convert.ToInt64(line.Trim(), 16);
                    if (_left == 0) { ReadLine(_s); _done = true; return 0; }
                }
                if (_left == 0) { _done = true; return 0; }
                int want = _left < 0 ? count : (int)Math.Min(count, _left);
                int n = _s.Read(buffer, offset, want);
                if (n <= 0) { _done = true; return 0; }
                if (_left > 0) _left -= n;
                if (!_chunked && _left == 0 && _framed) { /* the next Read reports the end */ }
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                // the socket belongs to the Conn (kept or closed there): nothing to close here
                base.Dispose(disposing);
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }
}
