// R-37 / R-41. Entry point of the *separate* signed worker helper. The Host has already
// compared the program directory against its signed archive. Neither it nor the shell
// loads application assemblies. Runtime files are those published for the Host.
using System.Reflection;
using System.Runtime.Loader;
using System.Text;

if (args is not ["exec", "--runtimeconfig", var settings, var entry] ||
    !Path.IsPathFullyQualified(settings) || !Path.IsPathFullyQualified(entry) ||
    Console.IsInputRedirected is false || Console.IsOutputRedirected is false)
    return 64;

var source = new FileInfo(entry);
var marker = new FileInfo(settings);
if (source is not { Exists:true, LinkTarget:null, Directory: { Exists:true, LinkTarget:null, Parent: { } parent } folder } ||
    source.Extension != ".dll" || !Named(source.Name) ||
    folder.Name.Length != 64 || !folder.Name.All(char.IsAsciiHexDigitLower) ||
    marker is not { Exists:true, LinkTarget:null, Name:"runtime.json", Length: < 128 } ||
    marker.DirectoryName != parent.FullName || File.ReadAllText(settings,Encoding.UTF8) != """{"longeWorker":1}""")
    return 65;

// Do not allow the bootstrap's arguments or default base to become application settings.
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY",folder.FullName + Path.DirectorySeparatorChar);
var loader = new AssemblyLoadContext("worker",isCollectible:false);
loader.Resolving += (context, name) =>
{
    var file = name.Name + ".dll";
    if (!Named(file)) return null;
    var path = new FileInfo(Path.Combine(folder.FullName,file));
    return path is { Exists:true,LinkTarget:null } ? context.LoadFromAssemblyPath(path.FullName) : null;
};
var main = loader.LoadFromAssemblyPath(source.FullName).EntryPoint;
if (main == null || !main.IsStatic) return 65;
var result = main.Invoke(null, main.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
if (result is Task<int> exitCode) return await exitCode;
if (result is Task task) await task;
return result is int status ? status : 0;

static bool Named(string name) => name.Length is > 4 and <= 96 &&
    char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
