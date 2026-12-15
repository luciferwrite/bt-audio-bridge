using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BTAudioBridge.Core.Settings;

/// <summary>
/// Stores <see cref="AppSettings"/> as <c>settings.json</c> inside a folder. Settings are read on
/// construction (falling back to defaults when missing/unreadable/corrupt) and written atomically
/// through a temporary file.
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

    /// <summary>Reads settings from <paramref name="folder"/>, falling back to normalized defaults.</summary>
    public JsonSettingsStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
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
    /// best-effort: if the folder or file cannot be written, the temporary file is removed and the
    /// exception is swallowed so a persistence failure cannot break the UI or shutdown.
    /// </remarks>
    public void Save()
    {
        Current.Normalize();
        var tempPath = FilePath + TempSuffix;
        try
        {
            var json = JsonSerializer.Serialize(Current, SerializerOptions) + Environment.NewLine;
            Directory.CreateDirectory(_folder);
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence: the previous settings file (if any) stays intact.
            TryDelete(tempPath);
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
                return CreateDefault();
            }

            settings.Normalize();
            return settings;
        }
        catch (Exception)
        {
            // Missing, unreadable, malformed or schema-incompatible settings must never prevent startup.
            return CreateDefault();
        }
    }

    private static AppSettings CreateDefault()
    {
        var settings = new AppSettings();
        settings.Normalize();
        return settings;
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
