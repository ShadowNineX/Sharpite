using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sharpite.Generator;

try
{
    if (args.Length < 3)
        throw new ArgumentException("Usage: Sharpite.Generator <sources.txt> <references.txt> <output-directory> [defines]");

    var compilation = LoadCompilation(args[0], args[1], args.Length > 3 ? args[3] : "");
    var contract = ContractReader.Read(compilation);
    var generator = new BindingGenerator(new CSharpEmitter(), new ClientEmitter());
    var files = generator.Generate(contract);

    Directory.CreateDirectory(args[2]);
    WriteIfChanged(Path.Combine(args[2], "Bindings.g.cs"), files.CSharp);
    WriteIfChanged(Path.Combine(args[2], "bindings.js"), files.JavaScript);
    WriteIfChanged(Path.Combine(args[2], "bindings.d.ts"), files.Declarations);
    ClientOutput.Export(files);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Sharpite generator: " + ex.Message);
    return 1;
}

static CSharpCompilation LoadCompilation(string sourceList, string referenceList, string defines)
{
    var sources = File.ReadAllLines(sourceList).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    foreach (var source in sources)
        if (!File.Exists(source)) throw new FileNotFoundException("Source file not found", source);

    var references = File.ReadAllLines(referenceList).Where(p => !string.IsNullOrWhiteSpace(p))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    foreach (var reference in references)
        if (!File.Exists(reference)) throw new FileNotFoundException("Reference not found", reference);

    var parse = new CSharpParseOptions(LanguageVersion.Preview,
        preprocessorSymbols: defines.Split(';', StringSplitOptions.RemoveEmptyEntries));
    var trees = sources.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), parse, p)).ToArray();
    return CSharpCompilation.Create("Contract", trees, references.Select(p => MetadataReference.CreateFromFile(p)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}

static void WriteIfChanged(string path, string content)
{
    if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content);
}
