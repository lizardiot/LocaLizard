namespace LocaLizard.Core;

public sealed class IsoPublishedWithoutAuditException : IOException
{
    public string OutputIsoPath { get; }
    public string AuditPath { get; }
    public string TemporaryAuditPath { get; }

    public IsoPublishedWithoutAuditException(string outputIsoPath, string auditPath, string temporaryAuditPath, Exception inner)
        : base($"ISO уже создан и опубликован: {outputIsoPath}. Не удалось сохранить JSON-аудит: {auditPath}. Временный отчёт сохранён: {temporaryAuditPath}. Повторная сборка не требуется; повторите только публикацию отчёта. Причина: {inner.Message}", inner)
    {
        OutputIsoPath = outputIsoPath;
        AuditPath = auditPath;
        TemporaryAuditPath = temporaryAuditPath;
    }
}

public static class IsoBuildPublisher
{
    public static async Task<string> PublishAsync(
        string stagedIso, string outputIso, string auditJson, CancellationToken ct)
    {
        var output = Path.GetFullPath(outputIso);
        var staged = Path.GetFullPath(stagedIso);
        var auditPath = output + ".localization-audit.json";
        var temporaryAudit = auditPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (!File.Exists(staged))
            throw new FileNotFoundException("Проверенный временный ISO не найден.", staged);
        if (File.Exists(output) || File.Exists(auditPath))
            throw new IOException("Итоговый ISO или его JSON-аудит уже существует; перезапись запрещена.");

        try
        {
            await File.WriteAllTextAsync(temporaryAudit, auditJson, ct);
            if (File.Exists(output) || File.Exists(auditPath))
                throw new IOException("Итоговый файл или JSON-аудит появился во время сборки; публикация отменена.");

            File.Move(staged, output, false);
            try
            {
                File.Move(temporaryAudit, auditPath, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IsoPublishedWithoutAuditException(output, auditPath, temporaryAudit, ex);
            }
            return output;
        }
        catch
        {
            if (!File.Exists(output))
            {
                try { if (File.Exists(temporaryAudit)) File.Delete(temporaryAudit); } catch { }
            }
            throw;
        }
    }
}
