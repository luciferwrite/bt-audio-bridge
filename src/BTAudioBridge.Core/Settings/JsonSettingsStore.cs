using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BTAudioBridge.Core.Settings;

/// <summary>
/// Stores <see cref="AppSettings"/> as <c>settings.json</c> inside a folder. Settings are read on
/// construction (falling back to defaults when missing/unreadable/corrupt) and written atomically
/// through a temporary file. Load and save failures are reported through the optional log callback.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    /// <summary>Name of the settings file inside the configured folder.</summary>
    public const string FileName = "settings.json";

    private const string TempSuffix = ".tmp";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _folder;
    private readonly Action<string>? _log;
    private readonly object _saveGate = new();

    /// <summary>Reads settings from <paramref name="folder"/>, falling back to normalized defaults.</summary>
    /// <param name="folder">Folder containing <c>settings.json</c>.</param>
    /// <param name="log">Optional sink for concise failure messages (for example <c>AppLog.Write</c>).</param>
    public JsonSettingsStore(string folder, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
        _log = log;
        FilePath = Path.Combine(folder, FileName);
        Current = Load();
    }

    /// <summary>Full path of the settings file (<c>&lt;folder&gt;/settings.json</c>).</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public AppSettings Current { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Normalizes <see cref="Current"/>, creates the folder when needed, writes
    /// <c>settings.json.tmp</c>, then replaces the real file with an overwrite move. Saving is
    /// best-effort: if the folder or file cannot be written, the temporary file is removed, the
    /// failure is reported through the optional log callback, and the exception is swallowed so a
    /// persistence failure cannot break the UI or shutdown. The previous settings file stays intact.
    /// Concurrent calls on this store are serialized so their temporary files cannot interleave.
    /// </remarks>
    public void Save()
    {
        string? failure = null;
        lock (_saveGate)
        {
            var tempPath = FilePath + TempSuffix;
            try
            {
                Current.Normalize();
                var json = JsonSerializer.Serialize(Current, SerializerOptions) + Environment.NewLine;
                Directory.CreateDirectory(_folder);
                File.WriteAllText(tempPath, json, Utf8NoBom);
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                TryDelete(tempPath);
                failure = $"Settings save failed ({FilePath}): {ex.GetType().Name}: {ex.Message}";
            }
        }

        if (failure is not null)
        {
            TryLog(_log, failure);
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return CreateDefault();
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), SerializerOptions);
            if (settings is null)
            {
                TryLog(
                    _log,
                    $"Settings load failed ({FilePath}): the file did not contain a settings object. Using defaults.");
                return CreateDefault();
            }

            settings.Normalize();
            return settings;
        }
        catch (Exception ex)
        {
            // Missing, unreadable, malformed or schema-incompatible settings must never prevent startup.
            TryLog(_log, $"Settings load failed ({FilePath}): {ex.GetType().Name}: {ex.Message}. Using defaults.");
            return CreateDefault();
        }
    }

    private static AppSettings CreateDefault()
    {
        var settings = new AppSettings();
        settings.Normalize();
        return settings;
    }

    private static void TryLog(Action<string>? log, string message)
    {
        if (log is null)
        {
            return;
        }

        try
        {
            log(message);
        }
        catch
        {
            // Logging is best-effort too: a faulty logger must not break settings load or save.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of the temporary file; the original save failure is what matters.
        }
    }
}
