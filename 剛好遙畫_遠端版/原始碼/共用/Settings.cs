using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteControl;

public class Settings
{
    const int Iterations = 210_000;

    public static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteDrawDirect");
    static readonly string FilePath = Path.Combine(Folder, "settings.json");

    /// <summary>自己架設的 Cloudflare 網站,例如 https://remote-draw.abc.workers.dev</summary>
    public string SiteUrl { get; set; } = "";
    /// <summary>部署網站時產生的金鑰,避免別人使用自己的免費額度。</summary>
    public string HostKey { get; set; } = "";
    /// <summary>自己設定的 8 位數代碼;空白表示使用自動更換的代碼。</summary>
    public string FixedCode { get; set; } = "";
    public bool PreventSleep { get; set; } = true;
    public bool AskBeforeConnect { get; set; } = true;
    public byte[]? PasswordSalt { get; set; }
    public byte[]? PasswordHash { get; set; }

    public static Settings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings() : new Settings(); }
        catch (JsonException) { return new Settings(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        // 只有這個使用者可以讀取
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void SetPassword(string password)
    {
        PasswordSalt = RandomNumberGenerator.GetBytes(16);
        PasswordHash = Hash(password, PasswordSalt);
    }

    public bool CheckPassword(string password) =>
        PasswordHash != null && CryptographicOperations.FixedTimeEquals(Hash(password, PasswordSalt!), PasswordHash);

    static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>讀取使用者輸入的固定代碼,可以有空格或全形數字。空白表示不使用固定代碼。</summary>
    public static bool TryReadCode(string? text, out string code)
    {
        code = string.Concat((text ?? "").Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c) && c != '-'));
        return code == "" || code.Length == 8 && code.All(char.IsAsciiDigit);
    }

    /// <summary>整理使用者貼上的網址,只留下 https://主機。測試時允許本機的 http。</summary>
    public static bool TryReadSite(string? text, out string site)
    {
        site = "";
        text = text?.Trim() ?? "";
        if (text == "") return false;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !(uri.Scheme == "https" && uri.Host.Contains('.') || uri.Scheme == "http" && uri.IsLoopback)) return false;
        site = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }
}
