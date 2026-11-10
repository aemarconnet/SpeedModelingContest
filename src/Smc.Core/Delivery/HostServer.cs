using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Smc.Core.Delivery
{
    public sealed class HttpRequestData
    {
        public string Method { get; set; } = "";

        /// <summary>The request target as sent ("/api/v1/attempts/abc"), which the signature covers.</summary>
        public string Path { get; set; } = "";

        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; set; } = Array.Empty<byte>();
        public string Remote { get; set; } = "";

        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    public sealed class HttpResponseData
    {
        public int Status { get; set; } = 200;
        public string ContentType { get; set; } = "application/json; charset=utf-8";
        public byte[] Body { get; set; } = Array.Empty<byte>();
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static HttpResponseData Json(int status, object value) =>
            new HttpResponseData { Status = status, Body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value)) };

        public static HttpResponseData Empty(int status) => new HttpResponseData { Status = status };
    }

    /// <summary>
    /// The host's HTTP/1.1 server (DESIGN.md 11), on TcpListener because HttpListener needs a URL ACL
    /// (admin rights) for LAN addresses. Content-Length bodies only, one request per connection.
    /// </summary>
    public sealed class HostServer : IDisposable
    {
        public const int MaxBodyBytes = 200 * 1024 * 1024;
        private const int MaxHeaderBytes = 32 * 1024;

        private readonly TcpListener listener;
        private readonly Func<HttpRequestData, HttpResponseData> handler;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        /// <param name="listenAddress">Empty: every network. "127.0.0.1": this PC only.</param>
        public HostServer(int port, Func<HttpRequestData, HttpResponseData> handler, string listenAddress = "")
        {
            var address = string.IsNullOrWhiteSpace(listenAddress) ? IPAddress.Any : IPAddress.Parse(listenAddress.Trim());
            listener = new TcpListener(address, port);
            this.handler = handler;
        }

        /// <summary>The port it listens on (the one given, or the one Windows chose for 0).</summary>
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public void Start()
        {
            listener.Start();
            Task.Run(AcceptLoopAsync);
        }

        public void Dispose()
        {
            stop.Cancel();
            try { listener.Stop(); } catch (SocketException) { }
        }

        private async Task AcceptLoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    Log.Warn("Host server accept: " + ex.Message);
                    continue;
                }
                _ = Task.Run(() => Serve(client));
            }
        }

        private void Serve(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 30000;
                client.SendTimeout = 30000;
                var stream = client.GetStream();
                HttpResponseData response;
                try
                {
                    var request = Read(stream);
                    request.Remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
                    try
                    {
                        response = handler(request);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Host request " + request.Method + " " + request.Path + " failed", ex);
                        response = HttpResponseData.Json(500, new { error = ex.Message });
                    }
                }
                catch (HttpError e)
                {
                    response = HttpResponseData.Json(e.Status, new { error = e.Message });
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
                {
                    return; // the station went away
                }
                try { Write(stream, response); }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) { }
            }
        }

        private sealed class HttpError : Exception
        {
            public HttpError(int status, string message) : base(message) { Status = status; }
            public int Status { get; }
        }

        private static HttpRequestData Read(NetworkStream stream)
        {
            // Headers: up to the blank line. Whatever came after it is the start of the body.
            var buffer = new byte[8192];
            var head = new MemoryStream();
            int end = -1, filled = 0;
            while (end < 0)
            {
                var n = stream.Read(buffer, 0, buffer.Length);
                if (n == 0) throw new IOException("connection closed");
                head.Write(buffer, 0, n);
                filled += n;
                end = IndexOfBlankLine(head.GetBuffer(), filled);
                if (end < 0 && filled > MaxHeaderBytes) throw new HttpError(431, "headers too large");
            }
            var all = head.GetBuffer();
            var lines = Encoding.ASCII.GetString(all, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 3) throw new HttpError(400, "bad request line");
            var request = new HttpRequestData { Method = first[0].ToUpperInvariant(), Path = first[1] };
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0) request.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }

            var length = 0L;
            if (request.Header("Content-Length") is string cl && !long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out length))
                throw new HttpError(400, "bad Content-Length");
            if (length > MaxBodyBytes) throw new HttpError(413, "body over " + MaxBodyBytes + " bytes");
            if (string.Equals(request.Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase) && length > 0)
            {
                var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                stream.Write(cont, 0, cont.Length);
            }

            var body = new byte[length];
            var already = (int)Math.Min(filled - (end + 4), length);
            Buffer.BlockCopy(all, end + 4, body, 0, already);
            var got = already;
            while (got < length)
            {
                var n = stream.Read(body, got, (int)Math.Min(body.Length - got, 1 << 20));
                if (n == 0) throw new IOException("body cut short");
                got += n;
            }
            request.Body = body;
            return request;
        }

        private static int IndexOfBlankLine(byte[] data, int count)
        {
            for (var i = 0; i + 3 < count; i++)
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n') return i;
            return -1;
        }

        private static void Write(Stream stream, HttpResponseData r)
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(r.Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(r.Status)).Append("\r\n");
            if (r.Body.Length > 0 || r.Status != 204 && r.Status != 304) head.Append("Content-Type: ").Append(r.ContentType).Append("\r\n");
            head.Append("Content-Length: ").Append(r.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            foreach (var h in r.Headers) head.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            head.Append("Connection: close\r\n\r\n");
            var bytes = Encoding.ASCII.GetBytes(head.ToString());
            stream.Write(bytes, 0, bytes.Length);
            if (r.Body.Length > 0) stream.Write(r.Body, 0, r.Body.Length);
            stream.Flush();
        }

        private static string Reason(int status)
        {
            switch (status)
            {
                case 200: return "OK";
                case 201: return "Created";
                case 204: return "No Content";
                case 304: return "Not Modified";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 409: return "Conflict";
                case 413: return "Payload Too Large";
                case 422: return "Unprocessable Entity";
                case 429: return "Too Many Requests";
                case 431: return "Request Header Fields Too Large";
                default: return status >= 500 ? "Server Error" : "Status";
            }
        }
    }
}
