using System.IO;
using System.Text;

namespace VPrintRouter.Services;

/// <summary>Small thread-safe file logger. Logging must never take the router down.</summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string LogFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VPrintRouter", "logs");
    private static readonly string LogFile = Path.Combine(LogFolder, "app.log");

    public static string FilePath => LogFile;

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message) => Write("WARN", message, null);
    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogFolder);

                try
                {
                    var info = new FileInfo(LogFile);
                    if (info.Exists && info.Length > 2 * 1024 * 1024)
                    {
                        File.Move(LogFile, LogFile + ".old", true);
                    }
                }
                catch
                {
                    // Rotation is best effort.
                }

                var builder = new StringBuilder();
                builder.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
                       .Append(" [").Append(level).Append("] ")
                       .Append(message);
                if (exception != null)
                {
                    builder.AppendLine().Append(exception);
                }
                File.AppendAllText(LogFile, builder + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Never let diagnostics break printing.
        }
    }
}
