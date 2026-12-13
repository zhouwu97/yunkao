using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

internal static class Launcher
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MbIconError = 0x00000010;

    [STAThread]
    private static int Main(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string appDir = Path.Combine(baseDir, "app");
        string targetExe = Path.Combine(appDir, "YunKao.App.exe");

        if (!File.Exists(targetExe))
        {
            MessageBoxW(
                IntPtr.Zero,
                "未找到主程序文件：\n" + targetExe + "\n\n请先完整解压压缩包，并保留与 YunKao.exe 同目录的 app 文件夹。",
                "融智云考桌面版",
                MbIconError);
            return 1;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = appDir,
                Arguments = BuildArguments(args),
                UseShellExecute = false,
            };
            Process.Start(startInfo);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBoxW(
                IntPtr.Zero,
                "启动融智云考失败：\n" + ex.Message,
                "融智云考桌面版",
                MbIconError);
            return 1;
        }
    }

    private static string BuildArguments(string[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        string[] quoted = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            quoted[i] = QuoteArgument(args[i]);
        }
        return string.Join(" ", quoted);
    }

    private static string QuoteArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (arg.IndexOfAny(new[] { ' ', '\t', '"', '\n', '\r' }) < 0) return arg;
        return "\"" + arg.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";
    }
}
