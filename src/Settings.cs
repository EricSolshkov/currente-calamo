using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CurrenteCalamo;

internal sealed record Settings
{
    public Device Role { get; init; }
    public string Address { get; init; } = "";
    public string BindAddress { get; init; } = "";
    public string SavedPeerCode { get; init; } = "";
    public string SavedLocalCode { get; init; } = "";
    public Rules Rules { get; init; } = new();
    public bool Clipboard { get; init; }
    public bool ClipboardImages { get; init; }
    public const int DefaultImageMiB = 32, MaxImageMiB = 128;
    public int ImageLimitMiB { get; init; } = DefaultImageMiB;
    public bool ClipboardOnSwitch { get; init; }
    public bool ShowStatus { get; init; } = true;

    private const string FileName = "settings.json";
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal static Settings Load(string? localAppData = null)
    {
        try
        {
            localAppData ??= LocalAppData;
            var folder = Path.Combine(localAppData, App.ProductId);
            // Once the new folder exists, deleting settings.json must reset the app.
            if (!Directory.Exists(folder)) folder = Path.Combine(localAppData, "CrossDeviceCursor");
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return new();
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
            if (s is not { Rules.IsValid: true } || !Enum.IsDefined(s.Role)) return new();
            return s.ImageLimitMiB is >= 1 and <= MaxImageMiB ? s : s with { ImageLimitMiB = DefaultImageMiB };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    internal void Save(string? localAppData = null)
    {
        var folder = Path.Combine(localAppData ?? LocalAppData, App.ProductId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
    }

    internal static string Protect(string text) => text.Length == 0 ? "" :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.ASCII.GetBytes(text), null, DataProtectionScope.CurrentUser));

    internal static string Reveal(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) return "";
        try
        {
            return Encoding.ASCII.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(encoded), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
    }
}

internal static class Lan
{
    public const int Port = 45832;
    public static bool Private(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32)
            || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    public static string[] LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .Select(n => n.GetIPProperties())
        .OrderByDescending(n => n.GatewayAddresses.Any(g => Private(g.Address)))
        .SelectMany(n => n.UnicastAddresses)
        .Select(a => a.Address).Where(Private).Select(a => a.ToString()).Distinct().ToArray();
}
