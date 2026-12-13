using Longe.LocalStorage;

namespace Longe.LocalStorage.Tests;

public sealed class Utf16StorageKeyTests
{
    [Fact]
    public void Sql_keys_preserve_all_code_units_and_ordinal_order_and_file_locators_are_bounded()
    {
        var all = new string(Enumerable.Range(0, 65536).Select(value => (char)value).ToArray());
        string[] values = ["a", "A", " ", "../", "\0", "\ud800", "\udc00", "\ufffd", "\\uD800", new string('x', 600) + "\0tail", all];
        Assert.Equal("0000D800DC00FFFD", Utf16StorageKey.Encode("\0\ud800\udc00\ufffd"));
        foreach (var value in values)
        {
            Assert.Equal(value, Utf16StorageKey.Decode(Utf16StorageKey.Encode(value)));
            Assert.Matches("^[0-9A-F]{64}$", Utf16StorageKey.Locator(value));
        }
        Assert.Equal(values.Length, values.Select(Utf16StorageKey.Locator).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(values.Order(StringComparer.Ordinal), values.Select(Utf16StorageKey.Encode).Order(StringComparer.Ordinal).Select(Utf16StorageKey.Decode));
        foreach (var invalid in new[] { "", "000", "d800", "G000", "0000Z" })
            Assert.Throws<FormatException>(() => Utf16StorageKey.Decode(invalid));
    }
}
