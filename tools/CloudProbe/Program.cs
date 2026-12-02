using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MacroPilot.Cloud;
using MacroPilot.Models;

// Explicitly creates a disposable test account. Run only on the build host; delete that account
// from the server using the reported username after verification. Never prints passwords/tokens.
if (args.Length != 2 || args[0] != "--execute") return 2;
string vault = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacroPilot", "cloud-session.bin");
if (File.Exists(vault)) throw new InvalidOperationException("Existing account session found; refusing to touch it.");
string username = "probe_" + Guid.NewGuid().ToString("N")[..16];
string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
string id = Guid.NewGuid().ToString("N");
var checks = new List<string>();
File.WriteAllText(args[1], JsonSerializer.Serialize(new { username, checks, completed = false }));
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
using var first = new CloudClient();
CloudClient? second = null;
try
{
    await first.Login(username, password, true, timeout.Token); checks.Add("register");
    // Constructor reads and decrypts the persisted session, verifying the real DPAPI path too.
    second = new CloudClient();
    await second.CheckSession(timeout.Token); checks.Add("encrypted-session-restore");
    await second.Login(username, password, false, timeout.Token); checks.Add("second-session-login");
    var plan = new MacroPlan { Name = "云端联调方案" };
    plan.Steps.Add(new MacroStep { Type = "Wait", DurationMs = 3000 });
    var payload = CloudPackage.Create(plan);
    var created = await first.Upload(id, 0, payload, timeout.Token);
    if (created.Revision != 1) throw new Exception("Unexpected revision");
    checks.Add("upload");
    if (!(await second.List(timeout.Token)).Plans.Any(p => p.Id == id)) throw new Exception("Plan missing");
    var download = await second.Download(id, timeout.Token);
    if (CloudPackage.Read(download.Payload, download.Metadata.Sha256).Steps[0].DurationMs != 3000) throw new Exception("Payload differs");
    checks.Add("cross-session-download");
    plan.Name = "云端联调更新";
    var updated = await second.Upload(id, 1, CloudPackage.Create(plan), timeout.Token);
    try { await first.Upload(id, 1, payload, timeout.Token); throw new Exception("Stale write accepted"); }
    catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Conflict) { checks.Add("conflict-rejected"); }
    await second.ChangePassword(password, password + "x", timeout.Token);
    try { await first.List(timeout.Token); throw new Exception("Old session accepted"); }
    catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Unauthorized) { checks.Add("password-revocation"); }
    await second.Delete(updated, timeout.Token); checks.Add("delete");
    await second.Logout(timeout.Token); checks.Add("logout");
    if (File.Exists(vault)) throw new Exception("Session cache remains");
    File.WriteAllText(args[1], JsonSerializer.Serialize(new { username, checks, completed = true }));
    Console.WriteLine($"Cloud integration passed: {checks.Count} checks; test account: {username}");
    return 0;
}
finally
{
    if (second?.Session != null) try { await second.Logout(CancellationToken.None); } catch { }
    if (first.Session != null) try { await first.Logout(CancellationToken.None); } catch { }
    second?.Dispose();
}
