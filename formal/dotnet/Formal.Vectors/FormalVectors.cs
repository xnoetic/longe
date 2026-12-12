using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

namespace Formal.Vectors;

/// <summary>
/// Shared loader for the committed Lean vector files. Replaces per-test "find the repository root, parse the
/// file, filter by op" boilerplate: files are parsed once per process, and every failure (missing file, wrong
/// shape, op without vectors, missing field) is a <see cref="FormalVectorContractException"/> naming the
/// file/op/field. The only accepted file shape is <c>{"vectors":[{"op":…,"name":…,…}]}</c>.
/// </summary>
/// <remarks>
/// The vectors directory is the <see cref="DirectoryVariable"/> environment variable when set; otherwise the
/// loader walks up from the test output directory to the first directory holding the marker file and appends
/// the vectors path. Marker and path are the <c>FormalRootMarker</c> / <c>FormalVectorsPath</c> properties of
/// the loader project file.
/// </remarks>
public static class FormalVectors
{
    /// <summary>Environment variable that names the vectors directory and skips the marker search.</summary>
    public const string DirectoryVariable = "FORMAL_VECTORS_DIR";

    private static readonly ConcurrentDictionary<string, IReadOnlyList<FormalVector>> Cache = new(StringComparer.Ordinal);

    private static readonly Lazy<string> Root = new(ResolveVectorsDirectory);

    /// <summary>Absolute path of the directory holding the committed vector files.</summary>
    public static string VectorsDirectory => Root.Value;

    /// <summary>Absolute path of <paramref name="fileName"/> in <see cref="VectorsDirectory"/>.</summary>
    public static string PathOf(string fileName) => Path.Combine(VectorsDirectory, fileName);

    /// <summary>All vectors of a file, in file order.</summary>
    public static IReadOnlyList<FormalVector> All(string fileName) =>
        Cache.GetOrAdd(fileName, name => ReadFile(PathOf(name)));

    /// <summary>Vectors of <paramref name="op"/>; throws when the op has none (a renamed or deleted op).</summary>
    public static IReadOnlyList<FormalVector> Load(string fileName, string op)
    {
        var hits = All(fileName).Where(v => v.Op == op).ToList();
        if (hits.Count == 0)
        {
            var known = All(fileName).Select(v => v.Op).Distinct(StringComparer.Ordinal).Take(20).ToList();
            throw new FormalVectorContractException(
                $"{fileName}: no vectors for op '{op}' (ops in this file: {string.Join(", ", known)}). " +
                "Regenerate with `lake exe vectors` or update the replay test.");
        }

        return hits;
    }

    /// <summary>Parses the vector file at <paramref name="path"/> without caching; rejects any other shape.</summary>
    public static IReadOnlyList<FormalVector> ReadFile(string path)
    {
        var fileName = Path.GetFileName(path);
        if (!File.Exists(path))
        {
            throw new FormalVectorContractException(
                $"{fileName} does not exist ({path}). Generate it with `lake exe vectors`.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (JsonException error)
        {
            throw new FormalVectorContractException($"{fileName}: not valid JSON: {error.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("vectors", out var vectors) || vectors.ValueKind != JsonValueKind.Array)
            {
                throw new FormalVectorContractException(
                    $"{fileName}: root must be exactly {{\"vectors\":[…]}} with no other property.");
            }

            var result = new List<FormalVector>();
            var seen = new HashSet<(string Op, string Name)>();
            int index = 0;
            foreach (var vector in vectors.EnumerateArray())
            {
                if (vector.ValueKind != JsonValueKind.Object)
                {
                    throw new FormalVectorContractException(
                        $"{fileName}: vector #{index} is not an object ({Preview(vector)}).");
                }

                string Field(string name) =>
                    vector.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()!
                        : throw new FormalVectorContractException(
                            $"{fileName}: vector #{index} has no string '{name}' ({Preview(vector)}).");

                var formalVector = new FormalVector(fileName, Field("op"), Field("name"), vector.Clone());
                if (!seen.Add((formalVector.Op, formalVector.Name)))
                {
                    throw new FormalVectorContractException(
                        $"{fileName}: vector #{index} repeats op '{formalVector.Op}' name '{formalVector.Name}'.");
                }

                result.Add(formalVector);
                index++;
            }

            return result;
        }
    }

    private static string Preview(JsonElement element)
    {
        var text = element.GetRawText();
        return text[..Math.Min(120, text.Length)];
    }

    private static string ResolveVectorsDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Path.GetFullPath(overridden);
        }

        var marker = Setting("FormalRootMarker");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, marker)))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new FormalVectorContractException(
                $"No directory holding '{marker}' found above {AppContext.BaseDirectory}. Set the FormalRootMarker " +
                $"property of the loader project, or the {DirectoryVariable} environment variable.");
        }

        return Path.GetFullPath(Path.Combine(directory.FullName, Setting("FormalVectorsPath")));
    }

    private static string Setting(string key) =>
        typeof(FormalVectors).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value
        ?? throw new FormalVectorContractException(
            $"The loader assembly carries no '{key}' metadata; restore the {key} property in its project file.");
}
