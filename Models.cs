using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace NovaPlayer;

public sealed record MediaEntry(string FullPath)
{
    public string Name => Path.GetFileNameWithoutExtension(FullPath);
}

public sealed class AppSettings
{
    public double Volume { get; set; } = 0.8;
    public bool Loop { get; set; }
    public bool AssociationAsked { get; set; }
    public Dictionary<string, double> Positions { get; set; } = new();   // запоминание «на чём остановились»

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaPlayer", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}

internal static class NativeMethods
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    public static extern int StrCmpLogicalW(string a, string b);

    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}

/// <summary>Сравнение «как в проводнике»: серия 2 идёт перед серией 10.</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public int Compare(string? x, string? y) => NativeMethods.StrCmpLogicalW(x ?? "", y ?? "");
}

/// <summary>Регистрация приложения для видеоформатов (без прав администратора, в HKCU).</summary>
public static class FileAssociation
{
    public static readonly string[] Extensions =
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".flv",
        ".mpg", ".mpeg", ".ts", ".m2ts", ".mts", ".3gp", ".ogv"
    };

    public const string ProgId = "NovaPlayer.Video";
    public const string AppName = "Nova Player";
    private const string ExeName = "NovaPlayer.exe";

    public static void Register(string exePath)
    {
        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes")!;

        // ProgID: описание, иконка, команда открытия
        using (var k = classes.CreateSubKey(ProgId)!)
        {
            k.SetValue("", "Видеофайл Nova Player");
            using var icon = k.CreateSubKey("DefaultIcon")!;
            icon.SetValue("", $"\"{exePath}\",0");
            using var cmd = k.CreateSubKey(@"shell\open\command")!;
            cmd.SetValue("", $"\"{exePath}\" \"%1\"");
        }

        // Для пункта «Открыть с помощью»
        using (var app = classes.CreateSubKey($@"Applications\{ExeName}")!)
        {
            app.SetValue("FriendlyAppName", AppName);
            using var cmd = app.CreateSubKey(@"shell\open\command")!;
            cmd.SetValue("", $"\"{exePath}\" \"%1\"");
            using var types = app.CreateSubKey("SupportedTypes")!;
            foreach (var ext in Extensions) types.SetValue(ext, "");
        }

        foreach (var ext in Extensions)
        {
            using var k = classes.CreateSubKey($@"{ext}\OpenWithProgids")!;
            k.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }

        // Capabilities — чтобы программа появилась в «Параметры → Приложения по умолчанию»
        using (var cap = Registry.CurrentUser.CreateSubKey(@"Software\NovaPlayer\Capabilities")!)
        {
            cap.SetValue("ApplicationName", AppName);
            cap.SetValue("ApplicationDescription", "Современный видеоплеер");
            using var fa = cap.CreateSubKey("FileAssociations")!;
            foreach (var ext in Extensions) fa.SetValue(ext, ProgId);
        }
        using (var reg = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications")!)
            reg.SetValue("NovaPlayer", @"Software\NovaPlayer\Capabilities");

        NativeMethods.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);   // SHCNE_ASSOCCHANGED
    }
}
