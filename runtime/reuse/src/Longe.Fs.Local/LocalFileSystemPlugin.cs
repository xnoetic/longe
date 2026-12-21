using Cordis;
using Longe.Fs;

namespace Longe.Fs.Local;

/// <summary>Provides the local <see cref="IFileSystem"/>.</summary>
public sealed class LocalFileSystemPlugin(string? cwd = null) : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
        => context.Provide<IFileSystem>(new LocalFileSystem(cwd));
}
