using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Cercano.Desktop;

public sealed class CustomThemes(string directory)
{
    internal const int Limit = 65536;
    internal static CustomThemes Default()
    {
        var home = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        var path = Environment.GetEnvironmentVariable("CERCANO_THEMES_DIR");
        return new(Path.GetFullPath(string.IsNullOrEmpty(path) ? Path.Combine(home, "cercano", "themes") : path));
    }

    private static bool Valid(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 &&
        name[0] != '.' && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':') &&
        !Palette.Names.Contains(name, StringComparer.OrdinalIgnoreCase);

    private string Destination(string name) => Valid(name) ? Path.Combine(directory, name + ".yaml") : throw new InvalidDataException();

    internal IEnumerable<string> Names() => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*.yaml").Select(p => Path.GetFileNameWithoutExtension(p)!).Where(Valid).Order(StringComparer.Ordinal)
        : [];

    public Dictionary<string,string> Read(string name)
    {
        var path = Destination(name);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var file = File.OpenRead(path);
        if (file.Length > Limit) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return Parse(bytes);
    }

    // Accept only the terminal's flat colors map. Never expand aliases or deserialize objects.
    private static Dictionary<string,string> Parse(byte[] yaml)
    {
        if (yaml.Length > Limit) throw new InvalidDataException();
        try
        {
            var parser = new Parser(new StringReader(new UTF8Encoding(false, true).GetString(yaml)));
            parser.Consume<StreamStart>(); parser.Consume<DocumentStart>(); parser.Consume<MappingStart>();
            if (parser.Consume<Scalar>().Value != "colors") throw new InvalidDataException();
            parser.Consume<MappingStart>();
            var colors = new Dictionary<string,string>();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                var value = parser.Consume<Scalar>().Value;
                if (key.Length is 0 or > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                    !IsColor(value) || !colors.TryAdd(key, value))
                    throw new InvalidDataException();
            }
            parser.Consume<MappingEnd>(); parser.Consume<DocumentEnd>(); parser.Consume<StreamEnd>();
            if (colors.Count == 0) throw new InvalidDataException();
            if (colors.Remove("dim_amber", out var dim)) colors.TryAdd("dim", dim);
            return colors;
        }
        catch (Exception e) when (e is YamlException or DecoderFallbackException) { throw new InvalidDataException("Invalid theme.", e); }
    }

    internal static bool IsColor(string value) => value.Length == 7 && value[0] == '#' && value[1..].All(Uri.IsHexDigit);

    public void Delete(string name) => File.Delete(Destination(name));

    public string Import(string fileName, byte[] yaml)
    {
        if (!Valid(fileName) || !new[] { ".yaml", ".yml" }.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var name = Path.GetFileNameWithoutExtension(fileName);
        return Save(name, Parse(yaml));
    }

    public string Save(string name, IReadOnlyDictionary<string,string> colors)
    {
        var destination = Destination(name);
        var text = new StringBuilder("colors:\n");
        foreach (var (key, value) in colors)
        {
            if (!key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || !IsColor(value)) throw new InvalidDataException();
            text.Append($"  {key}: \"{value}\"\n");
        }
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        Parse(bytes);
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) output.Write(bytes);
            File.Move(temp, destination, overwrite: true);
            return name;
        }
        finally { File.Delete(temp); }
    }
}
