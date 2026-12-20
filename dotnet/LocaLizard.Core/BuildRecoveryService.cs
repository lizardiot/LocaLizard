using System.Security.Cryptography;
using System.Text.Json;

namespace LocaLizard.Core;

public sealed record BuildRecoveryItem(
    string WorkingDirectory,
    DateTimeOffset StartedAt,
    string LastStage,
    string LastStatus,
    string SourceStatus,
    string OutputStatus,
    IReadOnlyList<string> Findings);

public static class BuildRecoveryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task<IReadOnlyList<BuildRecoveryItem>> InspectAsync(
        string workRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workRoot))
            throw new ArgumentException("Укажите рабочий каталог.", nameof(workRoot));
        var root = Path.GetFullPath(workRoot);
        if (!Directory.Exists(root))
            return [];

        var results = new List<BuildRecoveryItem>();
        foreach (var directory in Directory.EnumerateDirectories(root, "LocaLizard_*")
                     .OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            var journalPath = Path.Combine(directory, "build-state.json");
            if (!File.Exists(journalPath)) continue;

            var findings = new List<string>();
            BuildJournalDocument? journal;
            try
            {
                var json = await File.ReadAllTextAsync(journalPath, ct);
                journal = JsonSerializer.Deserialize<BuildJournalDocument>(json, JsonOptions);
                if (journal is null || journal.SchemaVersion != 1)
                    throw new InvalidDataException("Неизвестная версия или пустое содержимое журнала.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                results.Add(new BuildRecoveryItem(directory, Directory.GetCreationTimeUtc(directory),
                    "journal_invalid", "error", "не проверен", "не проверен",
                    [$"Журнал невозможно прочитать: {ex.Message}", "Автоматическое продолжение не выполнялось."]));
                continue;
            }

            var latest = journal.Entries.LastOrDefault();
            var sourceStatus = "исходный ISO отсутствует";
            if (File.Exists(journal.SourceIso))
            {
                var expected = journal.Entries.LastOrDefault(x => x.Stage == "source_verified")?.Detail;
                if (!string.IsNullOrWhiteSpace(expected) &&
                    expected.StartsWith("SHA-256: ", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await using var stream = new FileStream(journal.SourceIso, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
                        var recorded = expected["SHA-256: ".Length..].Trim();
                        sourceStatus = actual.Equals(recorded, StringComparison.OrdinalIgnoreCase)
                            ? "SHA-256 совпадает"
                            : "SHA-256 НЕ совпадает";
                        if (sourceStatus.Contains("НЕ совпадает", StringComparison.Ordinal))
                            findings.Add("Исходный ISO отличается от сохранённой контрольной суммы.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        sourceStatus = "не удалось проверить SHA-256";
                        findings.Add("Ошибка проверки исходного ISO: " + ex.Message);
                    }
                }
                else sourceStatus = "файл найден, контрольная сумма не записана";
            }

            var outputStatus = File.Exists(journal.OutputIso)
                ? "итоговый файл существует"
                : "итоговый файл отсутствует";
            var mediaSources = Path.Combine(directory, "media", "sources");
            if (Directory.Exists(mediaSources))
            {
                var boot = File.Exists(Path.Combine(mediaSources, "boot.wim"));
                var installs = Directory.EnumerateFiles(mediaSources, "install*.wim",
                    SearchOption.TopDirectoryOnly).Any() ||
                    Directory.EnumerateFiles(mediaSources, "install*.swm",
                        SearchOption.TopDirectoryOnly).Any();
                findings.Add($"Промежуточный носитель: boot.wim={(boot ? "есть" : "нет")}, install WIM/SWM={(installs ? "есть" : "нет")}.");
            }
            findings.Add("Продолжение сборки не выполняется автоматически: целостность смонтированных WIM и промежуточных стадий требует отдельной проверки.");
            results.Add(new BuildRecoveryItem(directory, journal.StartedAt,
                latest?.Stage ?? "stage_unknown", latest?.Status ?? "unknown",
                sourceStatus, outputStatus, findings));
        }
        return results;
    }
}
