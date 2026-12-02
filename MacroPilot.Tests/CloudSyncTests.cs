using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MacroPilot.Cloud;
using MacroPilot.Models;
using MacroPilot.Services;
using Xunit;

namespace MacroPilot.Tests;

public sealed class CloudSyncTests
{
    [Fact]
    public void PackagePreservesNestedActionsAndDoesNotMutateLocalPlan()
    {
        var source = new MacroPlan { Name = "云端方案", LoopCount = 7 };
        var group = new MacroStep { Type = "Group", TargetPid = 1234, TargetProcess = "example" };
        group.Children.Add(new MacroStep { Type = "KeyTap", Key = "A" });
        group.FailAction = new MacroStep { Type = "Wait", DurationMs = 123 };
        source.Steps.Add(group);
        string before = PlanSnapshot.Capture(source);
        var payload = CloudPackage.Create(source);
        var copy = CloudPackage.Read(payload, CloudPackage.Hash(payload));
        Assert.Equal(before, PlanSnapshot.Capture(source));
        Assert.Equal(7, copy.LoopCount);
        Assert.Equal("A", copy.Steps[0].Children[0].Key);
        Assert.Equal(123, copy.Steps[0].FailAction!.DurationMs);
        Assert.Equal(0, copy.Steps[0].TargetPid);
        Assert.Equal("example", copy.Steps[0].TargetProcess);
    }

    [Fact]
    public void MissingImageFailsUploadInsteadOfSilentlyRemovingTemplate()
    {
        var plan = new MacroPlan { RunConditionImage = "file:" + new string('0', 64), RunConditionType = "ImageMatch" };
        string before = PlanSnapshot.Capture(plan);
        Assert.Throws<InvalidDataException>(() => CloudPackage.Create(plan));
        Assert.Equal(before, PlanSnapshot.Capture(plan));
    }

    [Fact]
    public void ImagesInNestedConditionsAndHooksRemainSelfContained()
    {
        string png = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1 });
        var plan = new MacroPlan();
        var step = new MacroStep { Type = "Group", CompleteAction = new MacroStep { ClickImage = png } };
        step.UntilConditions.Add(new ConditionItem { Type = "ImageMatch", Image = png });
        plan.Steps.Add(step);
        string payload = CloudPackage.Create(plan);
        var result = CloudPackage.Read(payload, CloudPackage.Hash(payload));
        Assert.Equal(png, result.Steps[0].CompleteAction!.ClickImage);
        Assert.Equal(png, result.Steps[0].UntilConditions[0].Image);
    }

    [Fact]
    public void CorruptDownloadIsNotAccepted()
    {
        string payload = CloudPackage.Create(new MacroPlan());
        Assert.Throws<InvalidDataException>(() => CloudPackage.Read(payload + " ", CloudPackage.Hash(payload)));
    }

    [Theory]
    [InlineData("{\"formatVersion\":2,\"plan\":{\"Name\":\"P\",\"Steps\":[]}}")]
    [InlineData("{\"formatVersion\":1,\"plan\":{\"Name\":\"P\",\"Steps\":null}}")]
    [InlineData("{\"formatVersion\":1,\"plan\":{\"Name\":\"P\",\"Steps\":[null]}}")]
    [InlineData("{\"formatVersion\":1,\"plan\":{\"Name\":\"P\",\"Steps\":[],\"RunConditions\":[null]}}")]
    public void InvalidCloudStructureIsRejected(string payload)
        => Assert.Throws<InvalidDataException>(() => CloudPackage.Read(payload, CloudPackage.Hash(payload)));

    [Fact]
    public async Task UploadSendsAuthenticationAndExactExpectedRevision()
    {
        using var handler = new Handler(async request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization.Parameter);
            Assert.Equal("\"7\"", Assert.Single(request.Headers.IfMatch).Tag);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("original payload", body.RootElement.GetProperty("payload").GetString());
            return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\":\"版本冲突\"}", Encoding.UTF8, "application/json") };
        });
        using var client = new CloudClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.invalid/") }, new("test-token", "u", "alice", long.MaxValue));
        var error = await Assert.ThrowsAsync<CloudApiException>(() => client.Upload(new string('a', 32), 7, "original payload", default));
        Assert.Equal(HttpStatusCode.Conflict, error.Status);
        Assert.Equal("版本冲突", error.Message);
    }

    [Fact]
    public async Task LargeResponseIsRejectedBeforeDeserialization()
    {
        using var handler = new Handler(_ =>
        {
            var content = new ByteArrayContent(Array.Empty<byte>());
            content.Headers.ContentLength = 100 * 1024 * 1024;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var client = new CloudClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.invalid/") }, null);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.List(default));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
