using System.Text;
using System.Text.Json;
using Longe.Core;

namespace Longe.Agent.Tests;

// W02: same independent inputs run against unmodified DSH (head) and legacy (head + tail).
public sealed class RetentionTests
{
    public static IEnumerable<object[]> Cases()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "clip-cases.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var item in doc.RootElement.EnumerateArray())
            yield return [item[0].GetString()!, item[1].GetInt32(), item[2].GetString()!, item[3].GetString()!];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void T08_DoesNotSplitSupplementaryCharacters(string input, int count, string head, string tail)
    {
        var actualHead = SurrogateSafeClip.KeepHead(input, count);
        var actualTail = SurrogateSafeClip.KeepTail(input, count);
        Assert.Equal(head, actualHead);
        Assert.Equal(tail, actualTail);
        var strict = new UTF8Encoding(false, true);
        Assert.Equal(head, strict.GetString(strict.GetBytes(actualHead)));
        Assert.Equal(tail, strict.GetString(strict.GetBytes(actualTail)));
    }
}
