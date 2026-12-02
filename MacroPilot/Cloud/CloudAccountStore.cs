using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace MacroPilot.Cloud;

public sealed record CloudLoginState(bool RememberPassword = false, bool AutoLogin = false,
    string Username = "", string Password = "", CloudSession? Session = null)
{
    // Never expose credentials through diagnostics or generated record formatting.
    public override string ToString() => nameof(CloudLoginState);
}

/// <summary>Optional per-Windows-user credentials, isolated from plans and portable settings.</summary>
public sealed class CloudAccountStore
{
    private readonly string _path;
    private readonly string _legacyPath;
    public CloudLoginState State { get; private set; } = new();
    public string? Warning { get; private set; }
    public CloudAccountStore(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacroPilot");
        _path = Path.Combine(directory, "cloud-login.bin");
        _legacyPath = Path.Combine(directory, "cloud-session.bin");
        try
        {
            if (File.Exists(_path)) State = JsonSerializer.Deserialize<CloudLoginState>(Decrypt(_path)) ?? new();
            else if (File.Exists(_legacyPath))
            {
                var legacy = JsonSerializer.Deserialize<CloudSession>(Decrypt(_legacyPath));
                if (legacy != null) State = new(false, true, legacy.Username, "", legacy);
            }
            State = State with { Username = State.Username ?? "", Password = State.RememberPassword ? State.Password ?? "" : "" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { State = new(); Warning = "无法读取本机保存的登录信息，请重新登录。"; }
    }
    private static byte[] Decrypt(string path)
    {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("登录信息文件过大。");
        return ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
    }
    public CloudSession? AutoSession => State.AutoLogin && State.Session is { } session &&
        session.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? session : null;
    public bool CanLoginWithPassword => State.AutoLogin && State.RememberPassword &&
        !string.IsNullOrEmpty(State.Username) && !string.IsNullOrEmpty(State.Password);

    public void SetPreferences(bool remember, bool automatic)
        => Save(State with { RememberPassword = remember, AutoLogin = automatic,
            Password = remember ? State.Password : "", Session = automatic ? State.Session : null });
    public void SaveSession(CloudSession session) => Save(State with
    {
        Session = State.AutoLogin ? session : null, Username = session.Username,
        Password = string.Equals(State.Username, session.Username, StringComparison.OrdinalIgnoreCase) ? State.Password : "",
    });
    public void SavePassword(string password) => Save(State with { Password = State.RememberPassword ? password : "" });
    public void InvalidateSession() => Save(State with { Session = null });
    public void StopAutoLogin() => Save(State with { AutoLogin = false, Session = null });

    private void Save(CloudLoginState next)
    {
        if (!next.RememberPassword) next = next with { Password = "" };
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(next), null, DataProtectionScope.CurrentUser);
        string temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            File.Move(temp, _path, true);
            State = next;
            if (File.Exists(_legacyPath)) File.Delete(_legacyPath);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
