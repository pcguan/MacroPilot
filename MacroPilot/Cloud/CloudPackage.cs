using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot.Cloud;

/// <summary>云端仅传输方案的自包含副本；不包含账户、设备设置或本地路径配置。</summary>
public static class CloudPackage
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 256 };
    private static readonly HashSet<string> ImageKeys = new() { "Image", "ClickImage", "RunConditionImage" };

    public static string Create(MacroPlan source)
    {
        var copy = source.Clone();
        var hashes = new HashSet<string>();
        ImageStore.CollectHashes(copy, hashes);
        foreach (var hash in hashes)
        {
            var bytes = ImageStore.Bytes("file:" + hash);
            if (bytes == null || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("方案引用的图片缺失或损坏，请修复后再上传。");
        }
        ImageStore.Inline(copy);
        // PID belongs to this machine. Keep process/title matching for the receiving device.
        void Portable(MacroStep step)
        {
            step.TargetPid = 0;
            foreach (var child in step.Children) Portable(child);
            foreach (var (_, hook) in step.HookList()) Portable(hook);
        }
        foreach (var step in copy.Steps) Portable(step);
        string payload = JsonSerializer.Serialize(new { formatVersion = 1, plan = copy }, Options);
        _ = Read(payload, Hash(payload));
        return payload;
    }

    public static string Hash(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    public static MacroPlan Read(string payload, string expectedHash)
    {
        if (Encoding.UTF8.GetByteCount(payload) > MaxBytes) throw new InvalidDataException("方案超过 8 MiB 限制。");
        if (!Hash(payload).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("方案内容校验失败，未导入本地。");
        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 256 });
        var root = json.RootElement;
        if (!root.TryGetProperty("formatVersion", out var version) || !version.TryGetInt32(out int v) || v != 1)
            throw new InvalidDataException("不支持的方案格式，请升级客户端。");
        if (!root.TryGetProperty("plan", out var plan) || !plan.TryGetProperty("Steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("方案缺少动作列表。");
        ValidateJson(root, 0, new int[1]);
        var result = plan.Deserialize<MacroPlan>(Options) ?? throw new InvalidDataException("方案内容为空。");
        if (string.IsNullOrWhiteSpace(result.Name) || result.Name.Length > 120 || result.Steps == null || result.RunConditions == null)
            throw new InvalidDataException("方案名称或结构无效。");
        void ValidateSteps(IEnumerable<MacroStep> items)
        {
            foreach (var step in items)
            {
                if (step == null || step.Children == null || step.RunConditions == null || step.UntilConditions == null)
                    throw new InvalidDataException("方案动作结构无效。");
                if (step.RunConditions.Any(c => c == null) || step.UntilConditions.Any(c => c == null))
                    throw new InvalidDataException("方案条件结构无效。");
                ValidateSteps(step.Children);
                ValidateSteps(step.HookList().Select(h => h.Hook));
            }
        }
        if (result.RunConditions.Any(c => c == null)) throw new InvalidDataException("方案条件结构无效。");
        ValidateSteps(result.Steps);
        return result;
    }

    private static void ValidateJson(JsonElement element, int depth, int[] nodes)
    {
        if (depth > 240 || ++nodes[0] > 200_000) throw new InvalidDataException("方案结构过深或过大。");
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (ImageKeys.Contains(property.Name))
                {
                    if (property.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException("图片字段无效。");
                    var image = property.Value.GetString()!;
                    if (image.Length > 0)
                    {
                        var bytes = Convert.FromBase64String(image);
                        if (bytes.Length < 8 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                            throw new InvalidDataException("方案图片必须为 PNG。");
                    }
                }
                ValidateJson(property.Value, depth + 1, nodes);
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateJson(item, depth + 1, nodes);
    }
}
