// RefFixups: adjusts stripped Beat Saber reference assemblies (beat-forge/beatsaber-stripped) in place
// so the PC plugin compiles against them the way it compiles against the owner's real game installs.
//
// The stripped assemblies are "virtualized": non-virtual instance methods were made public virtual,
// but without the modreq(InAttribute) that C# requires on `in` parameters of virtual methods. The
// compiler rejects calls to such methods with CS0570 ("is not supported by the language"). Methods that
// were virtual in the original game already carry the modreq, so "virtual + `in` parameter without
// modreq" identifies exactly the methods the virtualizer touched. Two modes fix them:
//
//   devirtualize (default)  Makes those methods non-virtual again. This matches game versions whose
//                           installed assemblies are not virtualized on disk (1.34.x and later): the
//                           compiled call signature is then identical to the one the game has.
//
//   bsipa-legacy            Adds the missing modreq, exactly as the BSIPA injector does when it
//                           virtualizes the game assemblies on disk (IPA.Injector/Virtualizer.cs), and
//                           makes NestedPrivate types public with the same recursion BSIPA uses. This
//                           matches game versions where BSIPA rewrites the installed assemblies (1.29.1).
//
// Usage: RefFixups <Managed directory> [--mode devirtualize|bsipa-legacy]
// Only assemblies that change are rewritten. Never commit, cache or upload the results.

using Mono.Cecil;
using Mono.Cecil.Rocks;

if (args.Length < 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: RefFixups <Managed directory> [--mode devirtualize|bsipa-legacy]");
    return 2;
}

var managedDir = Path.GetFullPath(args[0]);
var modeIndex = Array.IndexOf(args, "--mode");
var mode = modeIndex >= 0 && modeIndex + 1 < args.Length ? args[modeIndex + 1] : "devirtualize";
if (mode is not ("devirtualize" or "bsipa-legacy"))
{
    Console.Error.WriteLine($"Unknown mode '{mode}'");
    return 2;
}
var legacy = mode == "bsipa-legacy";

using var resolver = new InMemoryResolver(managedDir);
var pending = new List<(string Path, AssemblyDefinition Assembly)>();
int totalMethods = 0, totalTypes = 0;

foreach (var path in Directory.GetFiles(managedDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
{
    var name = Path.GetFileName(path);
    // Unity/Mono base class libraries are not virtualized and are never patched.
    if (name.StartsWith("System", StringComparison.OrdinalIgnoreCase) || name is "mscorlib.dll" or "netstandard.dll")
        continue;

    AssemblyDefinition assembly;
    try
    {
        assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
    }
    catch (BadImageFormatException)
    {
        continue; // not a managed assembly
    }

    var module = assembly.MainModule;
    TypeReference? inAttribute = null;
    int methods = 0, types = 0;

    if (legacy)
    {
        foreach (var type in module.Types)
            types += PublicizeNestedLikeBsipa(type);
    }

    foreach (var type in module.GetTypes())
    {
        foreach (var method in type.Methods)
        {
            if (!method.IsVirtual || method.IsAbstract || method.HasOverrides)
                continue;
            var inParams = method.Parameters.Where(IsInParameterWithoutModreq).ToList();
            if (inParams.Count == 0)
                continue;

            if (legacy)
            {
                inAttribute ??= module.ImportReference(new TypeReference("System.Runtime.InteropServices", "InAttribute", module, module.TypeSystem.CoreLibrary));
                foreach (var p in inParams)
                    p.ParameterType = p.ParameterType.MakeRequiredModifierType(inAttribute);
            }
            else
            {
                method.IsVirtual = false;
                method.IsNewSlot = false;
                method.IsFinal = false;
            }
            methods++;
        }
    }

    if (methods + types == 0)
    {
        assembly.Dispose();
        continue;
    }

    Console.WriteLine($"{name}: {methods} method(s) fixed, {types} nested type(s) made public");
    totalMethods += methods;
    totalTypes += types;
    pending.Add((path, assembly));
}

// Write after everything is read so no input file is still in use.
foreach (var (path, assembly) in pending)
{
    var output = new MemoryStream();
    assembly.Write(output);
    assembly.Dispose();
    File.WriteAllBytes(path, output.ToArray());
}

Console.WriteLine($"RefFixups ({mode}): {pending.Count} assembly(ies) changed, {totalMethods} method(s) fixed, {totalTypes} nested type(s) made public");
return 0;

static bool IsInParameterWithoutModreq(ParameterDefinition p) =>
    p.ParameterType is ByReferenceType
    && p.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");

// Same traversal as BSIPA's VirtualizedModule.VirtualizeType: nested types of interfaces and abstract
// types (and of SceneControl/ConfigUI) are not visited.
static int PublicizeNestedLikeBsipa(TypeDefinition type)
{
    int count = 0;
    if (type.IsNestedPrivate)
    {
        type.IsNestedPublic = true;
        count++;
    }
    if (type.IsInterface || type.IsAbstract || type.Name is "SceneControl" or "ConfigUI")
        return count;
    foreach (var nested in type.NestedTypes)
        count += PublicizeNestedLikeBsipa(nested);
    return count;
}

// Reads referenced assemblies into memory so no file handle stays open while outputs are written.
sealed class InMemoryResolver : BaseAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition> cache = new(StringComparer.Ordinal);

    public InMemoryResolver(string directory)
    {
        AddSearchDirectory(directory);
    }

    public override AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        if (!cache.TryGetValue(name.FullName, out var assembly))
        {
            assembly = Resolve(name, new ReaderParameters { AssemblyResolver = this, InMemory = true });
            cache[name.FullName] = assembly;
        }
        return assembly;
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var assembly in cache.Values)
            assembly.Dispose();
        cache.Clear();
        base.Dispose(disposing);
    }
}
