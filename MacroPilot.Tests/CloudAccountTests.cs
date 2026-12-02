using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MacroPilot.Cloud;
using Xunit;

namespace MacroPilot.Tests;

public sealed class CloudAccountTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "MacroPilot-account-tests-" + Guid.NewGuid().ToString("N"));
    private static CloudSession Session(long expires = long.MaxValue, string user = "alice") => new("disposable-test-token", "id-" + user, user, expires);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public void PasswordIsOptionalEncryptedAndRemovedWhenUnchecked()
    {
        var store = new CloudAccountStore(_dir);
        store.SaveSession(Session()); store.SavePassword("secret-test-password");
        Assert.Equal("", new CloudAccountStore(_dir).State.Password);
        store.SetPreferences(true, true); store.SaveSession(Session()); store.SavePassword("secret-test-password");
        var reloaded = new CloudAccountStore(_dir);
        Assert.Equal("secret-test-password", reloaded.State.Password);
        Assert.NotNull(reloaded.AutoSession);
        Assert.DoesNotContain("secret-test-password", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(_dir, "cloud-login.bin"))));
        Assert.DoesNotContain("secret-test-password", reloaded.State.ToString());
        store.SetPreferences(false, false);
        reloaded = new CloudAccountStore(_dir);
        Assert.Equal("", reloaded.State.Password); Assert.Null(reloaded.AutoSession);
    }
    [Fact]
    public void ExplicitLogoutDisablesAutoLoginButCanKeepRememberedPassword()
    {
        var store = new CloudAccountStore(_dir); store.SetPreferences(true, true);
        store.SaveSession(Session()); store.SavePassword("remembered-password"); store.StopAutoLogin();
        var reloaded = new CloudAccountStore(_dir);
        Assert.False(reloaded.State.AutoLogin); Assert.Null(reloaded.State.Session);
        Assert.False(reloaded.CanLoginWithPassword); Assert.Equal("remembered-password", reloaded.State.Password);
    }
    [Fact]
    public void ChangingAccountDoesNotCarryPreviousPassword()
    {
        var store = new CloudAccountStore(_dir); store.SetPreferences(true, true);
        store.SaveSession(Session()); store.SavePassword("alice-password"); store.SaveSession(Session(user: "bob"));
        Assert.Equal("", new CloudAccountStore(_dir).State.Password);
    }
    [Fact]
    public void LegacySessionMigratesWithoutInventingPassword()
    {
        Directory.CreateDirectory(_dir);
        string legacy = Path.Combine(_dir, "cloud-session.bin");
        File.WriteAllBytes(legacy, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(Session()), null, DataProtectionScope.CurrentUser));
        var store = new CloudAccountStore(_dir);
        Assert.NotNull(store.AutoSession); Assert.False(store.State.RememberPassword); Assert.Equal("", store.State.Password);
        store.SetPreferences(false, false);
        Assert.False(File.Exists(legacy)); Assert.Null(new CloudAccountStore(_dir).AutoSession);
    }
    [Fact]
    public void CorruptCredentialsDoNotBlockLocalUseOrTriggerLogin()
    {
        Directory.CreateDirectory(_dir); File.WriteAllText(Path.Combine(_dir, "cloud-login.bin"), "corrupt");
        var store = new CloudAccountStore(_dir);
        Assert.NotNull(store.Warning); Assert.Null(store.AutoSession); Assert.False(store.CanLoginWithPassword);
    }
    [Fact]
    public async Task DisabledAutoLoginMakesNoRequests()
    {
        var store = new CloudAccountStore(_dir); store.SaveSession(Session());
        using var client = Client(store, _ => throw new Exception("Must not connect"));
        Assert.False(await CloudSignIn.Restore(client, store, default));
    }
    [Fact]
    public async Task ExpiredSessionUsesSavedPasswordOnce()
    {
        var store = new CloudAccountStore(_dir); store.SetPreferences(true, true);
        store.SaveSession(Session(1)); store.SavePassword("remembered-password");
        int calls = 0;
        using var client = Client(store, request =>
        {
            calls++; Assert.Equal("/auth/login", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(Session()), Encoding.UTF8, "application/json") };
        });
        Assert.True(await CloudSignIn.Restore(client, store, default)); Assert.Equal(1, calls);
        Assert.NotNull(store.AutoSession);
    }
    [Fact]
    public async Task RejectedPasswordDisablesFutureAutomaticAttempts()
    {
        var store = new CloudAccountStore(_dir); store.SetPreferences(true, true);
        store.SaveSession(Session(1)); store.SavePassword("old-password");
        int calls = 0;
        using var client = Client(store, _ => { calls++; return new(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"bad password\"}") }; });
        await Assert.ThrowsAsync<CloudApiException>(() => CloudSignIn.Restore(client, store, default));
        Assert.False(store.State.AutoLogin); Assert.False(await CloudSignIn.Restore(client, store, default)); Assert.Equal(1, calls);
    }
    [Fact]
    public async Task NetworkFailureDoesNotSendSavedPasswordOrRemoveCredentials()
    {
        var store = new CloudAccountStore(_dir); store.SetPreferences(true, true);
        store.SaveSession(Session()); store.SavePassword("remembered-password");
        int calls = 0;
        using var client = Client(store, request => { calls++; Assert.Equal("/auth/me", request.RequestUri!.AbsolutePath); throw new HttpRequestException("offline"); });
        await Assert.ThrowsAsync<HttpRequestException>(() => CloudSignIn.Restore(client, store, default));
        Assert.Equal(1, calls); Assert.True(store.State.AutoLogin); Assert.Equal("remembered-password", store.State.Password);
    }
    private static CloudClient Client(CloudAccountStore store, Func<HttpRequestMessage, HttpResponseMessage> response)
        => new(new HttpClient(new Handler(response)) { BaseAddress = new Uri("https://test.invalid/") }, store.AutoSession, store.SaveSession, store.InvalidateSession);
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(response(request));
    }
}
