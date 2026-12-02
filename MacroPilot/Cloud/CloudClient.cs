using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MacroPilot.Cloud;

public sealed record CloudSession(string Token, string UserId, string Username, long Expires);
public sealed record CloudPlanInfo(string Id, string Name, int Revision, string Sha256, long Bytes, long UpdatedAt)
{
    public string Details => $"v{Revision}  ·  {Bytes / 1024.0:F1} KiB  ·  {DateTimeOffset.FromUnixTimeSeconds(UpdatedAt).LocalDateTime:g}";
    public string Display => $"{Name}  ·  {Details}";
}
public sealed record CloudDownload(CloudPlanInfo Metadata, string Payload);
public sealed record CloudPlanList(List<CloudPlanInfo> Plans);
public sealed class CloudApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>按需创建；不在启动、执行引擎、保存本地方案的路径上联网。</summary>
public sealed class CloudClient : IDisposable
{
    public const string Endpoint = "https://nas.pcguan.cn/macropilot/api/";
    private readonly HttpClient _http;
    private readonly Action<CloudSession> _save;
    private readonly Action _clear;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 256 };
    public CloudSession? Session { get; private set; }
    internal CloudClient(HttpClient http, CloudSession? session, Action<CloudSession>? save = null, Action? clear = null)
    { _http = http; Session = session; _save = save ?? (_ => { }); _clear = clear ?? (() => { }); }
    public CloudClient() : this(new CloudAccountStore()) { }
    public CloudClient(CloudAccountStore account) : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(Endpoint), Timeout = TimeSpan.FromSeconds(40) }, account.AutoSession, account.SaveSession, account.InvalidateSession) { }

    public async Task Login(string username, string password, bool register, CancellationToken ct)
    {
        var session = await Send<CloudSession>(HttpMethod.Post, register ? "auth/register" : "auth/login", new { username, password }, null, ct);
        Session = session;
        _save(session);
    }
    public async Task CheckSession(CancellationToken ct) => _ = await Send<JsonElement>(HttpMethod.Get, "auth/me", null, null, ct);
    public async Task Logout(CancellationToken ct)
    {
        try { await Send<JsonElement>(HttpMethod.Post, "auth/logout", new { }, null, ct); }
        finally { _clear(); Session = null; }
    }
    public async Task ChangePassword(string password, string newPassword, CancellationToken ct)
    {
        Session = await Send<CloudSession>(HttpMethod.Post, "auth/password", new { password, newPassword }, null, ct);
        _save(Session);
    }
    public Task<CloudPlanList> List(CancellationToken ct) => Send<CloudPlanList>(HttpMethod.Get, "plans", null, null, ct);
    public Task<CloudDownload> Download(string id, CancellationToken ct) => Send<CloudDownload>(HttpMethod.Get, "plans/" + Id(id), null, null, ct);
    public Task<CloudPlanInfo> Upload(string id, int revision, string payload, CancellationToken ct)
        => Send<CloudPlanInfo>(HttpMethod.Put, "plans/" + Id(id), new { payload }, revision, ct);
    public async Task Delete(CloudPlanInfo plan, CancellationToken ct)
        => _ = await Send<JsonElement>(HttpMethod.Delete, "plans/" + Id(plan.Id), null, plan.Revision, ct);
    private static string Id(string id) => Guid.TryParseExact(id, "N", out _) ? id : throw new InvalidDataException("云端方案标识无效。");

    private async Task<T> Send<T>(HttpMethod method, string path, object? data, int? revision, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        ct = timeout.Token;
        using var request = new HttpRequestMessage(method, path);
        if (Session != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Session.Token);
        if (revision != null) request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        if (data != null) request.Content = new StringContent(JsonSerializer.Serialize(data, Json), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        int limit = response.IsSuccessStatusCode ? CloudPackage.MaxBytes * 2 + 65536 : 65536;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("云端响应超过大小限制。");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("云端响应超过大小限制。");
            output.Write(buffer, 0, read);
        }
        string text = Encoding.UTF8.GetString(output.ToArray());
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized && path != "auth/login" && path != "auth/password")
            { Session = null; _clear(); }
            string message = $"云端请求失败（{(int)response.StatusCode}）。";
            try { using var error = JsonDocument.Parse(text); message = error.RootElement.GetProperty("error").GetString() ?? message; }
            catch (JsonException) { }
            catch (KeyNotFoundException) { }
            throw new CloudApiException(response.StatusCode, message);
        }
        return JsonSerializer.Deserialize<T>(text, Json) ?? throw new InvalidDataException("云端响应为空。");
    }
    public void Dispose() => _http.Dispose();
}
