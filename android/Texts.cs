using System.Reflection;

namespace ChatOnLAN.AndroidApp;

internal static class Texts
{
    internal static string Resource(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith(name)))!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    private static readonly Dictionary<string,string> Values = Resource("TEXTES.md")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.TrimEnd('\r').Split('=', 2))
        .Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => parts[1]);
    internal static string T(string key) => Values[key];
}
