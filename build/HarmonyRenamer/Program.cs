using Mono.Cecil;

// 使い方: HarmonyRenamer <入力フォルダ> <出力フォルダ> <プラグインのアセンブリ名> <新しい Harmony のアセンブリ名>
//   入力フォルダの 0Harmony.dll を <新しい名前>.dll として書き出し、
//   <プラグイン>.dll (と .pdb) の 0Harmony への参照を新しい名前へ書き換えて出力フォルダへ書き出す。
if (args.Length != 4)
{
    Console.Error.WriteLine("usage: HarmonyRenamer <inputDir> <outputDir> <pluginAssemblyName> <newHarmonyName>");
    return 2;
}

var (inputDir, outputDir, pluginName, newName) = (args[0], args[1], args[2], args[3]);
const string OldName = "0Harmony";
Directory.CreateDirectory(outputDir);

using (var harmony = AssemblyDefinition.ReadAssembly(Path.Combine(inputDir, OldName + ".dll")))
{
    harmony.Name.Name = newName;
    harmony.MainModule.Name = newName + ".dll";
    harmony.Write(Path.Combine(outputDir, newName + ".dll"));
}

var pluginPath = Path.Combine(inputDir, pluginName + ".dll");
var hasPdb = File.Exists(Path.ChangeExtension(pluginPath, ".pdb"));
using (var plugin = AssemblyDefinition.ReadAssembly(pluginPath, new ReaderParameters { ReadSymbols = hasPdb }))
{
    var references = plugin.MainModule.AssemblyReferences.Where(r => r.Name == OldName).ToList();
    if (references.Count == 0)
    {
        Console.Error.WriteLine($"{pluginName}.dll は {OldName} を参照していません。");
        return 1;
    }
    foreach (var reference in references)
        reference.Name = newName;
    plugin.Write(Path.Combine(outputDir, pluginName + ".dll"), new WriterParameters { WriteSymbols = hasPdb });
}

Console.WriteLine($"HarmonyRenamer: {OldName} -> {newName} ({outputDir})");
return 0;
