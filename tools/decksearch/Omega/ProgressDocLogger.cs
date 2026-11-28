using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class ProgressDocLogger
{
    private static readonly object Sync = new();
    private static readonly List<string> Lines = new();
    private const string Marker = "\n---\n\n## 八、 实时施工与实机训练进度看板（自动更新）\n";

    public static void Log(string repoRoot, string message)
    {
        Console.WriteLine(message);
        Console.Out.Flush();
        lock (Sync)
        {
            string stamped = "- [" + DateTime.Now.ToString("HH:mm:ss") + "] " + message;
            Lines.Add(stamped);
            try
            {
                string docPath = Path.Combine(repoRoot, "docs", "209-AI对弈与生态演化系统重构方案.md");
                if (!File.Exists(docPath)) return;
                string raw = File.ReadAllText(docPath, Encoding.UTF8);
                int idx = raw.IndexOf(Marker, StringComparison.Ordinal);
                string baseBody = idx >= 0 ? raw.Substring(0, idx) : raw.TrimEnd();
                var sb = new StringBuilder(baseBody.Length + 2048);
                sb.Append(baseBody);
                sb.Append(Marker);
                sb.AppendLine();
                foreach (var line in Lines.TakeLast(32))
                    sb.AppendLine(line);
                File.WriteAllText(docPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}