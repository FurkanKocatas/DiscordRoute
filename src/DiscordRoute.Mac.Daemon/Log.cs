namespace DiscordRoute.Mac;

/// <summary>Daemon log: /Library/Logs/DiscordRoute/daemon.log (rotated at 5 MB) and stdout.</summary>
static class Log
{
    static readonly object Gate = new();
    public static string? File { get; set; }

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (Gate)
        {
            if (File is null) { Console.WriteLine(line); return; }   // under launchd the file is the log
            try
            {
                var fi = new FileInfo(File);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024) System.IO.File.Move(fi.FullName, fi.FullName + ".1", overwrite: true);
                System.IO.File.AppendAllText(File, line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
