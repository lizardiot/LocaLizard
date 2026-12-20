using System.Text;
using LocaLizard.Core;

namespace LocaLizard.App;

internal sealed class PreflightReviewForm : Form
{
    private readonly Func<Task<BuildPreflightReport>> _analyze;
    private readonly Action<PreflightItem> _jumpToInput;
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        RowHeadersVisible = false, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText
    };
    private readonly Label _summary = new() { AutoSize = true };
    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly Button _continue = new() { Text = "Продолжить сборку", AutoSize = true };
    private BuildPreflightReport _report;
    public BuildPreflightReport Report => _report;

    public PreflightReviewForm(
        BuildPreflightReport report,
        Func<Task<BuildPreflightReport>> analyze,
        Action<PreflightItem> jumpToInput)
    {
        _report = report;
        _analyze = analyze;
        _jumpToInput = jumpToInput;

        Text = "Предварительная проверка ISO";
        Width = 1000;
        Height = 680;
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterParent;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var header = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        header.Controls.Add(_summary);
        header.Controls.Add(new Label { Text = "Показать:", AutoSize = true, Padding = new Padding(12, 4, 0, 0) });
        _filter.Items.AddRange(["Все результаты", "Только ошибки", "Ошибки и предупреждения"]);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => RenderRows();
        header.Controls.Add(_filter);
        layout.Controls.Add(header, 0, 0);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Level", HeaderText = "Уровень", Width = 120 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Проверка", Width = 220 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Detail", HeaderText = "Подробности", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.CellDoubleClick += (_, _) => JumpToSelected();
        layout.Controls.Add(_grid, 0, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 8, 0, 0)
        };
        var copy = new Button { Text = "Копировать отчёт", AutoSize = true };
        var jump = new Button { Text = "Перейти к полю", AutoSize = true };
        var refresh = new Button { Text = "Повторить проверку", AutoSize = true };
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        copy.Click += (_, _) => Clipboard.SetText(_report.ToDisplayString());
        jump.Click += (_, _) => JumpToSelected();
        refresh.Click += async (_, _) => await RefreshAsync();
        _continue.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        footer.Controls.AddRange([copy, jump, refresh, _continue, cancel]);
        layout.Controls.Add(footer, 0, 2);
        CancelButton = cancel;
        RenderRows();
    }

    private void RenderRows()
    {
        _grid.Rows.Clear();
        var items = _filter.SelectedIndex switch
        {
            1 => _report.Items.Where(x => x.Level == "error"),
            2 => _report.Items.Where(x => x.Level is "error" or "warning"),
            _ => _report.Items.AsEnumerable()
        };
        foreach (var item in items.OrderBy(x => x.Level == "error" ? 0 : x.Level == "warning" ? 1 : 2)
                     .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var index = _grid.Rows.Add(item.Level.ToUpperInvariant(), item.Name, item.Detail);
            _grid.Rows[index].Tag = item;
        }

        var errors = _report.Items.Count(x => x.Level == "error");
        var warnings = _report.Items.Count(x => x.Level == "warning");
        var info = _report.Items.Count(x => x.Level == "info");
        _summary.Text = $"Индексов: {_report.Images.Count}; ошибок: {errors}; предупреждений: {warnings}; сведений: {info}.";
        _continue.Enabled = _report.CanProceed;
        _continue.Text = _report.CanProceed ? "Продолжить сборку" : "Сначала исправьте ошибки";
    }

    private void JumpToSelected()
    {
        if (_grid.CurrentRow?.Tag is PreflightItem item)
            _jumpToInput(item);
    }

    private async Task RefreshAsync()
    {
        var oldText = _summary.Text;
        _summary.Text = "Повторная проверка…";
        foreach (Control control in Controls)
            if (control is TableLayoutPanel panel)
                foreach (Control child in panel.Controls)
                    if (child is FlowLayoutPanel flow)
                        foreach (Control button in flow.Controls)
                            if (button is Button b) b.Enabled = false;
        try
        {
            _report = await _analyze();
            RenderRows();
        }
        catch (Exception ex)
        {
            _summary.Text = oldText + " Ошибка повторной проверки: " + ex.Message;
        }
        finally
        {
            foreach (Control control in Controls)
                if (control is TableLayoutPanel panel)
                    foreach (Control child in panel.Controls)
                        if (child is FlowLayoutPanel flow)
                            foreach (Control button in flow.Controls)
                                if (button is Button b && b != _continue) b.Enabled = true;
            _continue.Enabled = _report.CanProceed;
        }
    }
}
