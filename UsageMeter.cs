using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace FreeHandSharp;

// FreeHand runtime/agent.py standard USD rates per million tokens (2026-10).
// A gateway can charge different prices, so only estimate for the official endpoint.
internal sealed class UsageMeter(string? model)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long input, cached, output, context;
    private decimal? cost = 0;

    public void Add(UsageDetails usage)
    {
        long sent = usage.InputTokenCount ?? 0;
        long received = usage.OutputTokenCount ?? 0;
        long hit = usage.CachedInputTokenCount ?? 0;
        input += sent;
        output += received;
        cached += hit;
        context = sent + received;
        (decimal prompt, decimal cache, decimal reply) = model switch
        {
            "gpt-6.3-astra" => (8m, .40m, 40m),
            "gpt-6.2-astra" => (8m, .40m, 40m),
            "gpt-6.2-sol" or "gpt-6.1-sol" => (2m, .10m, 10m),
            "gpt-6.1-terra" => (1m, .05m, 5m),
            "gpt-6-astra" => (10m, 1m, 50m),
            "gpt-6-sol" => (2m, .20m, 10m),
            "gpt-6-luna" => (.10m, .01m, .50m),
            "gpt-5.6-sol" => (4m, .40m, 20m),
            "gpt-5.6-terra" => (2m, .20m, 12m),
            "gpt-5.6-luna" => (.20m, .02m, 1.20m),
            _ => (0m, 0m, 0m)
        };
        if (prompt == 0 || usage.InputTokenCount is null || usage.OutputTokenCount is null) cost = null;
        if (sent > 272_000) (prompt, cache, reply) = (prompt * 2, cache * 2, reply * 1.5m);
        cost += ((sent - hit) * prompt + hit * cache + received * reply) / 1_000_000;
    }

    public string Report(int turn)
    {
        string tokens = input + output == 0 ? "未返回用量" : $"上下文 {context} · 累计输入 {input}（缓存 {cached}）/ 输出 {output} tokens";
        if (cost.HasValue && input + output > 0) tokens += $" · 预估 ${cost:F5}";
        return $"第 {turn} 轮 · {tokens} · {clock.Elapsed.TotalSeconds:F1}s";
    }
}
