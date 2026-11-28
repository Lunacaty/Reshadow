using System.Globalization;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// 训练进度的唯一输出出口。
///
/// 每行都带 UTC 时间戳与已运行时长 —— 训练是长时间无人值守的，没有时间戳时
/// 只能靠文件 mtime 猜「这行是什么时候打的」，而这个猜测很容易错：
/// 进度行里的「(1648.4s)」是**该阶段完成时**的累计耗时，不是当前时刻。
/// 把它当成实时进度会得出完全相反的结论（把已完成的阶段看成卡住）。
/// </summary>
internal static class ProgressDocLogger
{
    private static readonly System.Diagnostics.Stopwatch Uptime = System.Diagnostics.Stopwatch.StartNew();

    public static void Log(string _, string message)
    {
        double elapsed = Uptime.Elapsed.TotalSeconds;
        string stamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Console.WriteLine($"[{stamp} UTC +{elapsed:F0}s] {message}");
        Console.Out.Flush();
    }
}
