using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>
/// 一批补答的用量。本地沿用的答案和服务商的前缀缓存分开统计，两者不是一回事。
/// 沿用旧答案不消耗 Token，不计入本次用量。
/// </summary>
public sealed class AnswerStats
{
    private readonly object _gate = new();
    private int _requests, _reused, _cached, _reported, _degraded, _failed;
    private long _input, _output, _comparableInput, _cacheRead;

    public int Requests { get { lock (_gate) return _requests; } }
    public int Reused { get { lock (_gate) return _reused; } }
    public int Cached { get { lock (_gate) return _cached; } }

    public void AddReused() { lock (_gate) _reused++; }
    public void AddCached() { lock (_gate) _cached++; }
    public void AddDegraded() { lock (_gate) _degraded++; }

    /// <summary>发出了请求但没有得到答案。</summary>
    public void AddFailure(AiUsage usage)
    {
        lock (_gate) _failed++;
        AddRequest(usage);
    }

    public void AddRequest(AiUsage usage)
    {
        lock (_gate)
        {
            _requests++;
            _input += usage.Input ?? 0;
            _output += usage.Output ?? 0;
            if (usage.Input is not { } input || usage.CacheRead is not { } read) return;
            _reported++;
            _comparableInput += input;
            _cacheRead += read;
        }
    }

    public string Describe()
    {
        lock (_gate)
        {
            string text = $"请求 AI {_requests} 次" + (_failed > 0 ? $"（{_failed} 次没有得到答案）" : "");
            if (_reused > 0) text += $"，沿用同题答案 {_reused} 题";
            if (_cached > 0) text += $"，沿用以前保存的答案 {_cached} 题";
            if (_degraded > 0) text += $"，{_degraded} 题没能查到应查的资料，详见日志";
            if (_requests == 0) return text;
            text += _input + _output == 0 ? "。接口未报告用量" : $"。输入 {_input:N0}、输出 {_output:N0} Token";
            if (_reported == 0) return text + "，服务商缓存用量未报告";
            text += $"，其中服务商缓存读取 {_cacheRead:N0}";
            if (_comparableInput > 0) text += $"（{(double)_cacheRead / _comparableInput:P0}）";
            return _reported == _requests ? text : text + $"，{_requests - _reported} 次未报告";
        }
    }
}
