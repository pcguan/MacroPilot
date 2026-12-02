using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MacroPilot.Cloud;
using MacroPilot.Models;

// Opt-in integration test. Only its disposable encrypted credential directory is touched.
// Delete the reported test account from the server after the run; never print passwords/tokens.
if (args.Length != 2 || args[0] != "--execute") return 2;
string directory = Path.Combine(Path.GetTempPath(), "MacroPilotCloudProbe-" + Guid.NewGuid().ToString("N"));
string username = "probe_" + Guid.NewGuid().ToString("N")[..16];
string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var checks = new List<string>();
File.WriteAllText(args[1], JsonSerializer.Serialize(new { username, checks, completed = false }));
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var firstAccount = new CloudAccountStore(Path.Combine(directory, "device1"));
firstAccount.SetPreferences(true, true);
using var first = new CloudClient(firstAccount);
var secondAccount = new CloudAccountStore(Path.Combine(directory, "device2"));
secondAccount.SetPreferences(true, true);
using var second = new CloudClient(secondAccount);
CloudClient? automatic = null;
try
{
    await first.Login(username, password, true, timeout.Token);
    firstAccount.SavePassword(password); checks.Add("register-and-remember-password");
    var restored = new CloudAccountStore(Path.Combine(directory, "device1"));
    if (restored.State.Password != password) throw new Exception("Saved password not restored");
    using (var restoredClient = new CloudClient(restored)) await restoredClient.CheckSession(timeout.Token);
    checks.Add("encrypted-session-password-restore");
    await second.Login(username, password, false, timeout.Token);
    secondAccount.SavePassword(password); checks.Add("second-device-login");
    var plans = Enumerable.Range(1, 3).Select(n =>
    {
        var plan = new MacroPlan { Name = "批量联调方案 " + n };
        plan.Steps.Add(new MacroStep { Type = "Wait", DurationMs = n * 1000 }); return plan;
    }).ToList();
    var uploaded = await CloudBatch.Run(plans, p => p.Name,
        (p, ct) => first.Upload(Guid.NewGuid().ToString("N"), 0, CloudPackage.Create(p), ct), timeout.Token);
    if (uploaded.Completed.Count != 3) throw new Exception(uploaded.Summary);
    checks.Add("upload-all-three");
    var selected = new[] { uploaded.Completed[0], uploaded.Completed[2] };
    async Task<MacroPlan> Download(CloudPlanInfo info, CancellationToken ct)
    {
        var data = await second.Download(info.Id, ct);
        return CloudPackage.Read(data.Payload, data.Metadata.Sha256);
    }
    var subset = await CloudBatch.Run(selected, p => p.Name, Download, timeout.Token);
    if (subset.Completed.Count != 2 || subset.Completed[1].Steps[0].DurationMs != 3000) throw new Exception("Subset differs");
    checks.Add("download-selected-two");
    var all = (await second.List(timeout.Token)).Plans;
    var downloaded = await CloudBatch.Run(all, p => p.Name, Download, timeout.Token);
    if (downloaded.Completed.Count != 3) throw new Exception(downloaded.Summary);
    checks.Add("download-all-three");
    var expired = new CloudAccountStore(Path.Combine(directory, "device3"));
    expired.SetPreferences(true, true); expired.SaveSession(first.Session! with { Expires = 1 }); expired.SavePassword(password);
    automatic = new CloudClient(expired);
    if (!await CloudSignIn.Restore(automatic, expired, timeout.Token)) throw new Exception("Automatic login failed");
    checks.Add("expired-session-password-auto-login");
    var target = uploaded.Completed[0];
    var original = CloudPackage.Create(plans[0]); plans[0].Name = "联调更新";
    await second.Upload(target.Id, 1, CloudPackage.Create(plans[0]), timeout.Token);
    try { await first.Upload(target.Id, 1, original, timeout.Token); throw new Exception("Stale write accepted"); }
    catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Conflict) { checks.Add("conflict-rejected"); }
    await second.ChangePassword(password, password + "x", timeout.Token); secondAccount.SavePassword(password + "x");
    try { await first.List(timeout.Token); throw new Exception("Old session accepted"); }
    catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Unauthorized) { checks.Add("password-revocation"); }
    var toDelete = (await second.List(timeout.Token)).Plans;
    var deleted = await CloudBatch.Run(toDelete, p => p.Name, async (p, ct) => { await second.Delete(p, ct); return p; }, timeout.Token);
    if (deleted.Completed.Count != 3) throw new Exception(deleted.Summary);
    checks.Add("delete-selected-three");
    secondAccount.StopAutoLogin(); await second.Logout(timeout.Token);
    var loggedOut = new CloudAccountStore(Path.Combine(directory, "device2"));
    if (loggedOut.State.AutoLogin || loggedOut.State.Session != null) throw new Exception("Logout retained automatic session");
    checks.Add("logout-disables-auto-login");
    loggedOut.SetPreferences(false, false);
    if (new CloudAccountStore(Path.Combine(directory, "device2")).State.Password.Length != 0) throw new Exception("Password remains");
    checks.Add("uncheck-forgets-password");
}
finally
{
    foreach (var client in new[] { automatic, second, first })
        if (client?.Session != null) try { await client.Logout(CancellationToken.None); } catch { }
    automatic?.Dispose();
    if (Directory.Exists(directory)) Directory.Delete(directory, true);
}
File.WriteAllText(args[1], JsonSerializer.Serialize(new { username, checks, completed = true, temporaryCredentialsRemoved = true }));
Console.WriteLine($"Cloud integration passed: {checks.Count} checks; test account: {username}");
return 0;
