// Writes src/Pageside.Engine/Unicode.bin, which is what \p{…} and case-insensitive matching need to know about characters.
//
//   npm pack @unicode/unicode-17.0.0 unicode-property-aliases-ecmascript unicode-property-value-aliases-ecmascript
//   dotnet run tools/unicode.cs -- <where unicode-17.0.0 is> <where property-aliases is> <where property-value-aliases is>
//
// Each line is the names of a property, a tab, and its characters. They are written as in the packages: how far it is to the next
// range and how long that is, in base 64.
#:property PublishAot=false

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args is not [var data, var propertyAliases, var valueAliases])
{
    Console.Error.WriteLine("Usage: dotnet run tools/unicode.cs -- <unicode> <property aliases> <property value aliases>");
    return 1;
}

string[] binary =
[
    "ASCII_Hex_Digit", "Alphabetic", "Bidi_Control", "Bidi_Mirrored", "Case_Ignorable", "Cased", "Changes_When_Casefolded", "Changes_When_Casemapped", "Changes_When_Lowercased",
    "Changes_When_NFKC_Casefolded", "Changes_When_Titlecased", "Changes_When_Uppercased", "Dash", "Default_Ignorable_Code_Point", "Deprecated", "Diacritic", "Emoji", "Emoji_Component",
    "Emoji_Modifier", "Emoji_Modifier_Base", "Emoji_Presentation", "Extended_Pictographic", "Extender", "Grapheme_Base", "Grapheme_Extend", "Hex_Digit", "IDS_Binary_Operator",
    "IDS_Trinary_Operator", "ID_Continue", "ID_Start", "Ideographic", "Join_Control", "Logical_Order_Exception", "Lowercase", "Math", "Noncharacter_Code_Point", "Pattern_Syntax",
    "Pattern_White_Space", "Quotation_Mark", "Radical", "Regional_Indicator", "Sentence_Terminal", "Soft_Dotted", "Terminal_Punctuation", "Unified_Ideograph", "Uppercase", "Variation_Selector",
    "White_Space", "XID_Continue", "XID_Start",
];
string[] sequences =
[
    "Basic_Emoji", "Emoji_Keycap_Sequence", "RGI_Emoji_Modifier_Sequence", "RGI_Emoji_Flag_Sequence", "RGI_Emoji_Tag_Sequence", "RGI_Emoji_ZWJ_Sequence", "RGI_Emoji",
];

var aliases = Aliases(File.ReadAllText(Path.Combine(propertyAliases, "index.mjs")));
var values = File.ReadAllText(Path.Combine(valueAliases, "index.mjs")).Split("new Map([").Skip(2).Select(Aliases).ToArray();
var output = new StringBuilder();
foreach (var (kind, prefix, names) in ((string, string, ILookup<string, string>)[])[("General_Category", "gc=", values[0]), ("Script", "sc=", values[1]), ("Script_Extensions", "scx=", values[1])])
{
    foreach (var folder in Directory.GetDirectories(Path.Combine(data, kind)).Order(StringComparer.Ordinal))
    {
        Add(prefix, Path.GetFileName(folder), names, Ranges(folder));
    }
}

foreach (var name in binary)
{
    Add("", name, aliases, Ranges(Path.Combine(data, "Binary_Property", name)));
}

foreach (var name in sequences)
{
    var texts = JsonSerializer.Deserialize<string[]>(Unpack(File.ReadAllText(Path.Combine(data, "Sequence_Property", name, "index.mjs"))))!;
    output.Append($"*{name}\t{string.Join(' ', texts)}\n");
}

// What characters become in upper and lower case, and when case doesn't matter, if they become one character.
foreach (var (name, folders) in ((string, string[])[])[("fold", ["Case_Folding/C", "Case_Folding/S"]), ("upper", ["Simple_Case_Mapping/Uppercase"]), ("lower", ["Simple_Case_Mapping/Lowercase"])])
{
    output.Append($"{name}\t{string.Join(' ', folders.Select(f => Unpack(File.ReadAllText(Path.Combine(data, f, "code-points.mjs")))))}\n");
}

var path = Path.Combine(FolderOf(), "..", "src", "Pageside.Engine", "Unicode.bin");
using (var file = File.Create(path))
using (var brotli = new BrotliStream(file, CompressionLevel.SmallestSize))
{
    brotli.Write(Encoding.UTF8.GetBytes(output.ToString()));
}

Console.WriteLine($"{output.Length} characters became {new FileInfo(path).Length} bytes.");
return 0;

static string FolderOf([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static ILookup<string, string> Aliases(string source) =>
    Regex.Matches(source, @"\['(\w+)', '(\w+)'\]").Where(m => m.Groups[1].Value != m.Groups[2].Value).ToLookup(m => m.Groups[2].Value, m => m.Groups[1].Value);

static string Ranges(string folder) => Regex.Match(File.ReadAllText(Path.Combine(folder, "ranges.mjs")), "'([A-Za-z0-9_-]*)'\\)").Groups[1].Value;

// What is long is packed with Brotli.
static string Unpack(string source)
{
    var text = Regex.Match(source, @"(?:Buffer\.from|JSON\.parse|decodeMapping)\('([^']*)'").Groups[1].Value;
    if (!source.Contains("Buffer.from"))
    {
        return text;
    }

    using var stream = new BrotliStream(new MemoryStream(Convert.FromBase64String(text)), CompressionMode.Decompress);
    return new StreamReader(stream).ReadToEnd();
}

void Add(string prefix, string name, ILookup<string, string> others, string ranges) => output.Append($"{string.Join(',', others[name].Prepend(name).Select(n => prefix + n))}\t{ranges}\n");
