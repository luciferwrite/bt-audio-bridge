using System;
using System.IO;
using System.Text;

namespace BTAudioBridge.Core.Logging;

/// <summary>
/// Thread-safe, append-only rolling text log. By default it writes to
/// <c>%APPDATA%\BTAudioBridge\app.log</c>; the application calls <see cref="Initialize"/> at startup to
/// pick the folder and rotation threshold. Only diagnostics are logged: callers must never pass audio
/// content.
/// </summary>
public static class AppLog
{
    private const string FileName = "app.log";
    private const int DefaultMaxBytes = 2 * 1024 * 1024;

    private static readonly object Gate = new();

    private static string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BTAudioBridge",
        FileName);

    private static int _maxBytes = DefaultMaxBytes;

    /// <summary>Full path of the current log file. Defaults to <c>%APPDATA%\BTAudioBridge\app.log</c>.</summary>
    public static string FilePath
    {
        get
        {
            lock (Gate)
            {
                return _filePath;
            }
        }
    }

    /// <summary>
    /// Selects the log folder and rotation threshold, and creates the folder. A threshold of zero or less
    /// falls back to 2 MB. Failures are swallowed so a logging setup problem never blocks startup.
    /// </summary>
    public static void Initialize(string folder, int maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        try
        {
            var path = Path.Combine(folder, FileName);

            // Record the choice even if creating the folder fails; Write retries the directory and swallows
            // its own failures, and FilePath keeps pointing at the requested location for "open log".
            lock (Gate)
            {
                _filePath = path;
                _maxBytes = maxBytes > 0 ? maxBytes : DefaultMaxBytes;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        catch
        {
            // Logging is best-effort; Write will try again and still never throw.
        }
    }

    /// <summary>
    /// Appends one timestamped line. When the next line would push the current file past the threshold,
    /// the current file is first moved to <c>app.log.1</c> (replacing an older <c>.1</c>) and a fresh
    /// current file is started. Never throws.
    /// </summary>
    public static void Write(string message)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}";
            lock (Gate)
            {
                var path = _filePath;
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (ShouldRotate(path, line))
                {
                    Rotate(path);
                }

                Append(path, line);
            }
        }
        catch
        {
            // A full disk, a removed folder or a locked file must never affect the caller.
        }
    }

    /// <summary>
    /// Decides whether writing <paramref name="line"/> would exceed the threshold. Rotation happens before
    /// the append so the active file normally stays under the limit and always keeps the newest lines;
    /// a single line larger than the threshold is allowed to overshoot and rotates on the next write.
    /// </summary>
    private static bool ShouldRotate(string path, string line)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
            {
                return false;
            }

            return info.Length + Encoding.UTF8.GetByteCount(line) > _maxBytes;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Moves the current file to <c>.1</c>, overwriting an older backup. If another program holds the
    /// current file without allowing renames, rotation is skipped for now and the append below still
    /// happens; a later write retries.
    /// </summary>
    private static void Rotate(string path)
    {
        try
        {
            var backup = path + ".1";
            if (File.Exists(path))
            {
                File.Move(path, backup, overwrite: true);
            }
        }
        catch
        {
            // Keep appending to the current file; losing rotation is far better than losing the log line.
        }
    }

    /// <summary>
    /// Appends a line, sharing the file for read/write/delete so external editors and viewers do not block
    /// logging.
    /// </summary>
    private static void Append(string path, string line)
    {
        using var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(line);
    }
}
