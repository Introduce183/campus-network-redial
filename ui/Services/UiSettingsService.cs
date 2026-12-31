using System.IO;
using System.Text;
using System.Text.Json;

namespace CampusNetwork.Services;

public sealed record UiSettings(bool IsDark = false, int BackdropIndex = 0, int SniScope = 0);

public static class UiSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string DefaultSettingsPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CampusNetworkRedial",
            "ui-settings.json");

    public static UiSettings Load(string? path = null)
    {
        string target = path ?? DefaultSettingsPath();
        try
        {
            if (!File.Exists(target))
                return new UiSettings();

            string json = File.ReadAllText(target, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<UiSettings>(json, JsonOptions);
            if (parsed == null)
                return new UiSettings();

            return Normalize(parsed);
        }
        catch
        {
            return new UiSettings();
        }
    }

    public static bool Save(UiSettings settings, string? path = null)
    {
        string target = path ?? DefaultSettingsPath();
        try
        {
            var normalized = Normalize(settings);
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            string tmp = target + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, target, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static UiSettings Normalize(UiSettings settings)
    {
        int backdrop = settings.BackdropIndex is >= 0 and <= 2 ? settings.BackdropIndex : 0;
        int sniScope = settings.SniScope is >= 0 and <= 1 ? settings.SniScope : 0;
        return new UiSettings(settings.IsDark, backdrop, sniScope);
    }
}
