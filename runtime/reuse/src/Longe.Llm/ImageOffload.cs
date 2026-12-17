namespace Longe.Llm;

/// <summary>发送与压力估算共享的、有序图片出现次数淘汰规则。</summary>
public static class ImageOffload
{
    /// <summary>计算要替换的最旧图片前缀；长度单位由调用方的实际表示决定。</summary>
    public static int PrefixCount(IReadOnlyList<long> lengths, long maxBytes,
        int maxImages = int.MaxValue, long byteQuantum = 1, int countQuantum = 1)
    {
        ArgumentNullException.ThrowIfNull(lengths);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxImages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteQuantum);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countQuantum);
        long total = 0;
        foreach (var length in lengths)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            total = checked(total + length);
        }
        var excessBytes = Math.Max(0, total - maxBytes);
        var excessCount = Math.Max(0L, (long)lengths.Count - maxImages);
        if (excessBytes == 0 && excessCount == 0) return 0;
        var removeCount = ((excessCount + countQuantum - 1) / countQuantum) * countQuantum;
        var byteQuanta = excessBytes / byteQuantum + (excessBytes % byteQuantum == 0 ? 0 : 1);
        // 量化目标超过 long 时，不存在能满足它的有限前缀。
        if (byteQuanta > long.MaxValue / byteQuantum) return lengths.Count;
        var removeBytes = byteQuanta * byteQuantum;
        long removedBytes = 0;
        var count = 0;
        foreach (var length in lengths)
        {
            var byteTargetMet = removeBytes == 0
                || (byteQuantum == 1 ? removedBytes >= removeBytes : removedBytes > removeBytes);
            if (count >= removeCount && byteTargetMet) break;
            removedBytes += length;
            count++;
        }
        return count;
    }
}
