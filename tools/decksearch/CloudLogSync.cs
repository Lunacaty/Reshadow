using System.Net.Http.Headers;
using System.Text;

namespace ShadowverseFan.DeckSearch;

/// <summary>
/// 把云端（Colab bridge）上的训练日志拉回本地，供实验台的「训练监控」读取。
///
/// 设计约束：
///   · 凭据只从环境变量 <c>BRIDGE_URL</c> / <c>BRIDGE_TOKEN</c> 读取，绝不写进源码、
///     日志、异常消息或 API 响应 —— 该端点只对外暴露「成功/失败原因」与字节数。
///   · 只做单向拉取，不向云端下发任何指令：训练进程在云端独立运行，
///     本程序不参与它的生命周期，避免观测面变成控制面。
///   · 远端路径可用 <c>BRIDGE_TRAIN_LOG</c> 覆盖，默认 <c>/content/reshadow/train_main.log</c>。
///   · 单文件上限 32MB：训练日志正常情况下只有几 KB，超过说明远端路径配错了
///     （例如指到了 .otraj 轨迹），宁可拒绝而不是把内存撑爆。
/// </summary>
internal static class CloudLogSync
{
    private const long MaxBytes = 32L * 1024 * 1024;

    internal sealed record SyncResult(bool Ok, string Message, long Bytes, string LocalPath);

    private static HttpClient? _client;

    private static HttpClient Client
    {
        get
        {
            if (_client != null) return _client;
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            return _client;
        }
    }

    internal static (string Url, string Token, string RemotePath)? ReadConfig()
    {
        string url = Environment.GetEnvironmentVariable("BRIDGE_URL")?.Trim().TrimEnd('/') ?? "";
        string token = Environment.GetEnvironmentVariable("BRIDGE_TOKEN")?.Trim() ?? "";
        if (url.Length == 0 || token.Length == 0) return null;
        string remote = Environment.GetEnvironmentVariable("BRIDGE_TRAIN_LOG")?.Trim() ?? "";
        // 留空表示「自动发现」：训练日志名每轮都不同（train_main / refine2 / refine_main…），
        // 写死单个文件名会让同步永远拉到一份早已停更的旧文件，
        // 表现为「点了同步但页面一点没变」。
        if (remote.Length == 0) remote = "";
        return (url, token, remote);
    }

    internal static SyncResult Sync(string localPath)
    {
        var cfg = ReadConfig();
        if (cfg is not { } c)
            return new SyncResult(false, "未配置 BRIDGE_URL / BRIDGE_TOKEN 环境变量，无法从云端拉取。", 0, localPath);

        try
        {
            // 未显式指定时，先向云端问「哪个 .log 最新」，再下载它。
            string remotePath = c.RemotePath;
            if (remotePath.Length == 0)
            {
                string disc = DiscoverLatestLog(c.Url, c.Token);
                Console.Error.WriteLine($"[CloudLogSync] 自动发现结果: {disc ?? "(失败)"}");
                remotePath = disc ?? "/content/reshadow/train_main.log";
            }
            else
            {
                Console.Error.WriteLine($"[CloudLogSync] 使用显式 BRIDGE_TRAIN_LOG: {remotePath}");
            }

            // 与 colab_ctl.py 使用同一组端点与鉴权头，保持单一事实来源。
            string reqUrl = c.Url + "/download?path=" + Uri.EscapeDataString(remotePath);
            using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
            req.Headers.UserAgent.ParseAdd("ReshadowCloudLogSync/1.0");

            using var resp = Client.Send(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                return new SyncResult(false, $"云端返回 HTTP {(int)resp.StatusCode}（{resp.ReasonPhrase}）。", 0, localPath);

            long? declared = resp.Content.Headers.ContentLength;
            if (declared is > MaxBytes)
                return new SyncResult(false, $"远端文件 {declared} 字节超过 32MB 上限，疑似路径配错。", 0, localPath);

            using var stream = resp.Content.ReadAsStream();
            string dir = Path.GetDirectoryName(Path.GetFullPath(localPath))!;
            Directory.CreateDirectory(dir);

            // 先写临时文件再原子替换：拉取中途失败不会把本地日志截断成半截，
            // 否则页面会读到残缺日志并误报「训练已停止」。
            string tmp = localPath + ".sync.tmp";
            long total = 0;
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[64 * 1024];
                int n;
                while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > MaxBytes)
                    {
                        fs.Dispose();
                        try { File.Delete(tmp); } catch { }
                        return new SyncResult(false, "远端文件超过 32MB 上限，已中止。", 0, localPath);
                    }
                    fs.Write(buf, 0, n);
                }
            }
            File.Move(tmp, localPath, overwrite: true);
            return new SyncResult(true, $"已同步 {total} 字节。", total, localPath);
        }
        catch (Exception ex)
        {
            // 只回传异常类型与简短消息；绝不含 token。
            return new SyncResult(false, $"拉取失败：{ex.GetType().Name}：{Trim(ex.Message)}", 0, localPath);
        }
    }

    /// <summary>
    /// 问云端「/content/reshadow 下哪个 .log 最新」，返回其绝对路径。
    /// 走 bridge 的 /exec + /poll：先提交一条只读的 ls，再轮询结果。
    /// 失败时返回 null，调用方退回默认路径。
    /// </summary>
    private static string DiscoverLatestLog(string url, string token)
    {
        try
        {
            string jobId = "sync-" + Guid.NewGuid().ToString("N")[..12];
            string cmd = "ls -t /content/reshadow/*.log 2>/dev/null | head -n 1";
            var body = System.Text.Json.JsonSerializer.Serialize(new { id = jobId, cmd, cwd = "/content/reshadow" });
            using var req = new HttpRequestMessage(HttpMethod.Post, url + "/exec")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.UserAgent.ParseAdd("ReshadowCloudLogSync/1.0");
            using var resp = Client.Send(req);
            if (!resp.IsSuccessStatusCode) return null;

            // 轮询最多 10 秒：这是本地一条 ls，正常毫秒级返回。
            for (int i = 0; i < 20; i++)
            {
                using var poll = new HttpRequestMessage(HttpMethod.Get, url + "/poll/" + jobId);
                poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                poll.Headers.UserAgent.ParseAdd("ReshadowCloudLogSync/1.0");
                using var pr = Client.Send(poll);
                if (!pr.IsSuccessStatusCode) return null;
                using var doc = System.Text.Json.JsonDocument.Parse(pr.Content.ReadAsStream());
                if (!doc.RootElement.TryGetProperty("done", out var done) || !done.GetBoolean())
                {
                    Thread.Sleep(500);
                    continue;
                }
                if (!doc.RootElement.TryGetProperty("tail", out var tail)) return null;
                string text = tail.GetString() ?? "";
                foreach (string line in text.Split('\u000A'))
                {
                    string t = line.Trim();
                    if (t.StartsWith("/content/") && t.EndsWith(".log")) return t;
                }
                return null;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string Trim(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= 300 ? s : s.Substring(0, 300) + "…";
    }
}
