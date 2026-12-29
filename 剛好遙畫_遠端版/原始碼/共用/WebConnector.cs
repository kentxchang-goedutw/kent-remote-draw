using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;

namespace RemoteControl;

/// <summary>
/// 連到自己的網站。和瀏覽器一樣同時嘗試 IPv6 與 IPv4:有些學校的 IPv6 有位址卻不通,
/// 只照順序嘗試會一直等到逾時。連不上時也負責找出原因。
/// </summary>
static class WebConnector
{
    const int NextAddressMs = 250;

    static volatile string _issuer = "";
    static volatile bool _onlyIPv4;

    static readonly HttpMessageInvoker Invoker = new(new SocketsHttpHandler
    {
        ConnectCallback = async (context, stop) => new NetworkStream(await ConnectAsync(context.DnsEndPoint, stop), ownsSocket: true),
        DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero, // 換了網路後不要沿用舊的連線
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                _issuer = certificate?.Issuer ?? "";
                return errors == SslPolicyErrors.None;
            },
        },
    });

    public static async Task ConnectAsync(ClientWebSocket socket, Uri address, CancellationToken stop)
    {
        try { await socket.ConnectAsync(address, Invoker, stop); }
        catch
        {
            // 少數網路的 IPv6 連得上卻傳不了資料,下次改成只用 IPv4,再下次換回來
            _onlyIPv4 = !_onlyIPv4;
            throw;
        }
    }

    static async Task<Socket> ConnectAsync(DnsEndPoint target, CancellationToken stop)
    {
        var found = await Dns.GetHostAddressesAsync(target.Host, stop);
        var v4 = found.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        var v6 = found.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToArray();
        if (_onlyIPv4 && v4.Length > 0) v6 = [];
        var addresses = Enumerable.Range(0, Math.Max(v4.Length, v6.Length)).SelectMany(i => v6.Skip(i).Take(1).Concat(v4.Skip(i).Take(1))).ToArray();
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        using var others = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var attempts = new List<Task<Socket>>();
        Exception? failure = null;
        int next = 0;
        try
        {
            while (true)
            {
                if (next < addresses.Length) attempts.Add(OpenAsync(new IPEndPoint(addresses[next++], target.Port), others.Token));
                else if (attempts.Count == 0) throw failure!;

                // 等到有結果,或時間到就再多試一個位址
                var wait = next < addresses.Length ? Task.Delay(NextAddressMs, others.Token) : Task.Delay(Timeout.Infinite, others.Token);
                var done = await Task.WhenAny(attempts.Cast<Task>().Append(wait));
                stop.ThrowIfCancellationRequested();
                if (done is not Task<Socket> attempt) continue;
                attempts.Remove(attempt);
                if (attempt.IsCompletedSuccessfully) return attempt.Result;
                failure = attempt.Exception?.InnerException ?? new SocketException((int)SocketError.TimedOut);
            }
        }
        finally
        {
            others.Cancel();
            foreach (var attempt in attempts)
                _ = attempt.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        }
    }

    static async Task<Socket> OpenAsync(IPEndPoint address, CancellationToken stop)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await socket.ConnectAsync(address, stop); return socket; }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>用使用者看得懂的話說明連不上的原因。status 是連線時收到的 HTTP 狀態碼,沒有就是 0。</summary>
    public static async Task<string> ExplainAsync(Exception e, string siteUrl, CancellationToken stop)
    {
        if (Describe(e) is { } reason) return reason;
        try
        {
            // 一般網頁連得到,就表示只有 WebSocket 不通
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(10_000);
            using var request = new HttpRequestMessage(HttpMethod.Get, siteUrl + "/api/health");
            request.Headers.Add("User-Agent", UserAgent);
            using var response = await Invoker.SendAsync(request, timeout.Token);
            string body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (response.IsSuccessStatusCode && body.Contains("remote-draw")) return "網頁連得到,但 WebSocket 連線被網路擋下,請洽資訊組放行您的網站";
            if ((int)response.StatusCode is 200 or 404) return "這個網址不是剛好遙畫的網站,也可能被網路換成其他網頁";
            return $"連不上網站(網路回應 {(int)response.StatusCode}),可能需要先登入網路,或被網路設備擋下";
        }
        catch (Exception probe) when (probe is HttpRequestException or OperationCanceledException or IOException)
        {
            return Describe(probe) ?? (e is OperationCanceledException || probe is OperationCanceledException
                ? "連不上網站(連線逾時),可能被防火牆擋下" : "連不上網站(連線被網路中斷),可能被防火牆擋下");
        }
    }

    static string? Describe(Exception? e)
    {
        for (; e != null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
                return "找不到網站的位址,請檢查網路和網址,也可能是網路的 DNS 擋下了";
            if (e is SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.NetworkDown }) return "電腦沒有連上網路";
            if (e is AuthenticationException && _issuer != "") return $"網站憑證不受信任(簽發者:{ShortName(_issuer)}),可能是網路設備攔截,或電腦時間不正確";
            if (e is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError }) return "網路的 Proxy 拒絕連線,可能需要帳號密碼";
        }
        return null;
    }

    static string ShortName(string issuer)
    {
        string? part = issuer.Split(',', StringSplitOptions.TrimEntries).FirstOrDefault(p => p.StartsWith("O=")) ?? issuer.Split(',')[0];
        return part[(part.IndexOf('=') + 1)..].Trim('"');
    }

    public const string UserAgent = "Mozilla/5.0 (compatible; RemoteDraw/1.0)";
}
