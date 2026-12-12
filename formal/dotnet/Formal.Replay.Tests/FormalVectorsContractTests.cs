using Formal.Vectors;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// The loader's contract: one accepted file shape, and every failure names the file, op, vector and field.
/// </summary>
public sealed class FormalVectorsContractTests : IDisposable
{
    private const string FileName = "sample-vectors.json";

    private readonly string directory = Directory.CreateTempSubdirectory("formal-vectors-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void ReadFile_AcceptsTheOneShape()
    {
        var vectors = FormalVectors.ReadFile(Write(
            """{"vectors":[{"op":"gate","name":"open","locked":false,"limit":3,"expected":true}]}"""));

        var vector = Assert.Single(vectors);
        Assert.Equal(("gate", "open"), (vector.Op, vector.Name));
        Assert.False(vector.GetBoolean("locked"));
        Assert.Equal(3, vector.GetInt32("limit"));
        Assert.True(vector.Expected.GetBoolean());
    }

    [Theory]
    [InlineData("""[{"op":"gate","name":"open"}]""")]
    [InlineData("""{"cases":[]}""")]
    [InlineData("""{"vectors":{}}""")]
    [InlineData("""{"ops":["gate"],"vectors":[]}""")]
    public void ReadFile_RejectsAnyOtherRootShape(string json)
    {
        var error = Assert.Throws<FormalVectorContractException>(() => FormalVectors.ReadFile(Write(json)));

        Assert.Contains(FileName, error.Message);
        Assert.Contains("root must be exactly", error.Message);
    }

    [Fact]
    public void ReadFile_MissingFile_NamesTheFile()
    {
        var error = Assert.Throws<FormalVectorContractException>(
            () => FormalVectors.ReadFile(Path.Combine(directory, "absent-vectors.json")));

        Assert.Contains("absent-vectors.json does not exist", error.Message);
    }

    [Theory]
    [InlineData("""{"vectors":[{"name":"open"}]}""", "has no string 'op'")]
    [InlineData("""{"vectors":[{"op":"gate","name":7}]}""", "has no string 'name'")]
    [InlineData("""{"vectors":["gate"]}""", "is not an object")]
    [InlineData("""{"vectors":[{"op":"gate","name":"open"},{"op":"gate","name":"open"}]}""", "repeats op 'gate' name 'open'")]
    public void ReadFile_RejectsMalformedVectors(string json, string expectedMessage)
    {
        var error = Assert.Throws<FormalVectorContractException>(() => FormalVectors.ReadFile(Write(json)));

        Assert.Contains(FileName, error.Message);
        Assert.Contains(expectedMessage, error.Message);
    }

    [Fact]
    public void FieldAccess_NamesFileOpVectorAndField()
    {
        var vector = Assert.Single(FormalVectors.ReadFile(Write(
            """{"vectors":[{"op":"gate","name":"open","locked":"no"}]}""")));

        var missing = Assert.Throws<FormalVectorContractException>(() => vector.GetInt32("limit"));
        Assert.Contains($"formal vector {FileName}#gate/open: missing field 'limit' (present: op, name, locked)", missing.Message);

        var wrongKind = Assert.Throws<FormalVectorContractException>(() => vector.GetBoolean("locked"));
        Assert.Contains($"formal vector {FileName}#gate/open: field 'locked' expected boolean but was String", wrongKind.Message);
    }

    private string Write(string json)
    {
        var path = Path.Combine(directory, FileName);
        File.WriteAllText(path, json);
        return path;
    }
}
