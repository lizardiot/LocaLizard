using System.Diagnostics;
using System.Text;
using LocaLizard.Core;

namespace LocaLizard.App;

internal sealed class BuildRecoveryForm : Form
{
    private readonly string _workRoot;
    private readonly TextBox _report = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font("Consolas", 9F)
    };
    private readonly Label _status = new() { AutoSize = true, Text = "Готово к диагностике." };

    public BuildRecoveryForm(string workRoot)
    {
        _workRoot = workRoot;
        Text = "Диагностика прерванных сборок";
        Width = 900;
        Height = 620;
        MinimumSize = new Size(680, 440);
        StartPosition = FormStartPosition.CenterParent;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        layout.Controls.Add(new Label
        {
            Text = "Режим только для чтения. Автоматическое возобновление не выполняется: сначала проверьте входные файлы и промежуточные образы.",
            AutoSize = true, MaximumSize = new Size(840, 0), Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);
        layout.Controls.Add(_report, 0, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 8, 0, 0)
        };
        var refresh = new Button { Text = "Обновить диагностику", AutoSize = true };
        var copy = new Button { Text = "Копировать отчёт", AutoSize = true };
        var open = new Button { Text = "Открыть рабочую папку", AutoSize = true };
        var close = new Button { Text = "Закрыть", AutoSize = true, DialogResult = DialogResult.Cancel };
        refresh.Click += async (_, _) => await RefreshReportAsync();
        copy.Click += (_, _) => Clipboard.SetText(_report.Text);
        open.Click += (_, _) =>
        {
            if (Directory.Exists(_workRoot))
                Process.Start(new ProcessStartInfo { FileName = _workRoot, UseShellExecute = true });
        };
        footer.Controls.AddRange([refresh, copy, open, _status, close]);
        layout.Controls.Add(footer, 0, 2);
        CancelButton = close;
        Shown += async (_, _) => await RefreshReportAsync();
    }

    private async Task RefreshReportAsync()
    {
        _status.Text = "Читаю журналы сборки…";
        _report.Text = "";
        try
        {
            var items = await BuildRecoveryService.InspectAsync(_workRoot);
            if (items.Count == 0)
            {
                _report.Text = "Журналы build-state.json в каталогах LocaLizard_* не найдены.";
                _status.Text = "Найдено: 0";
                return;
            }

            var text = new StringBuilder();
            foreach (var item in items)
            {
                text.AppendLine($"Рабочая папка: {item.WorkingDirectory}");
                text.AppendLine($"Начало: {item.StartedAt:O}");
                text.AppendLine($"Последний этап: {item.LastStage} ({item.LastStatus})");
                text.AppendLine($"Исходный ISO: {item.SourceStatus}");
                text.AppendLine($"Результат: {item.OutputStatus}");
                foreach (var finding in item.Findings)
                    text.AppendLine("  • " + finding);
                text.AppendLine();
            }
            text.AppendLine("Не удаляйте рабочие папки до проверки результата. Не подключайте и не изменяйте промежуточные WIM вручную, пока не проверены их точки монтирования.");
            _report.Text = text.ToString();
            _status.Text = $"Найдено журналов: {items.Count}";
        }
        catch (Exception ex)
        {
            _report.Text = "Ошибка диагностики: " + ex;
            _status.Text = "Диагностика завершилась с ошибкой.";
        }
    }
}
