using System.Reflection;
using System.Text.Json;

namespace LocaLizard.Core;

public sealed record LoadedRunOptionsProfile(RunOptions Options, int SourceSchemaVersion);

public static class RunOptionsProfile
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string Serialize(RunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return JsonSerializer.Serialize(new ProfileEnvelope(CurrentSchemaVersion, options), JsonOptions);
    }

    public static RunOptions Deserialize(string json) => DeserializeWithVersion(json).Options;

    public static LoadedRunOptionsProfile DeserializeWithVersion(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Профиль пуст или имеет неверный формат.");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Корнем JSON-профиля должен быть объект.");

        if (!root.TryGetProperty("schemaVersion", out var versionElement) &&
            !root.TryGetProperty("SchemaVersion", out versionElement))
        {
            var legacy = root.Deserialize<RunOptions>(JsonOptions)
                ?? throw new InvalidDataException("Профиль пуст или имеет неверный формат.");
            return new LoadedRunOptionsProfile(legacy, 1);
        }

        if (!versionElement.TryGetInt32(out var version) || version < 1)
            throw new InvalidDataException("В профиле указана недопустимая версия схемы.");
        if (version > CurrentSchemaVersion)
            throw new InvalidDataException(
                $"Профиль создан более новой версией схемы ({version}); текущая версия поддерживает до {CurrentSchemaVersion}. Исходный файл не изменён.");

        if (!root.TryGetProperty("options", out var optionsElement) &&
            !root.TryGetProperty("Options", out optionsElement))
            throw new InvalidDataException("В профиле отсутствует объект options.");

        var options = optionsElement.Deserialize<RunOptions>(JsonOptions)
            ?? throw new InvalidDataException("Параметры профиля отсутствуют или имеют неверный формат.");
        return new LoadedRunOptionsProfile(options, version);
    }

    public static IReadOnlyList<string> DescribeDifferences(RunOptions current, RunOptions incoming)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);
        var properties = typeof(RunOptions).GetProperties(BindingFlags.Instance | BindingFlags.Public);
        return properties
            .Where(property => !Equals(property.GetValue(current), property.GetValue(incoming)))
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => $"{property.Name}: «{Format(property.GetValue(current))}» → «{Format(property.GetValue(incoming))}»")
            .ToArray();
    }

    public static RunOptions PreserveCurrentPaths(RunOptions incoming, RunOptions current) =>
        incoming with
        {
            SourceIso = current.SourceIso,
            OutputIso = current.OutputIso,
            WorkDirectory = current.WorkDirectory,
            PackageDirectory = current.PackageDirectory,
            DonorIso = current.DonorIso,
            FodDirectory = current.FodDirectory,
            LxpDirectory = current.LxpDirectory,
            UpdatesDirectory = current.UpdatesDirectory,
            DriverDirectory = current.DriverDirectory,
            UnattendFile = current.UnattendFile
        };

    public static void WriteAtomic(string path, RunOptions options)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Не удалось определить каталог профиля.");
        Directory.CreateDirectory(directory);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, Serialize(options));
            File.Move(temporary, fullPath, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static string Format(object? value) => value switch
    {
        null => "(не задано)",
        bool boolean => boolean ? "Да" : "Нет",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "(не задано)"
    };

    private sealed record ProfileEnvelope(int SchemaVersion, RunOptions Options);
}
