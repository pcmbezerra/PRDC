using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace PRDC;

/// <summary>
/// Diálogo de pré-visualização da importação de arquivos .rdp com escolha de RDG/grupo destino,
/// exibição explícita de bloqueios críticos e avisos informativos, sem mutar o workspace antes da confirmação.
/// </summary>
internal sealed class RdpImportPreviewDialog : Form
{
    private const int MaxRenderedPreviewRows = 2000;

    private readonly List<RdgFileSource> _availableSources;
    private readonly Func<RdgFileSource, RdgNode, RdpImportPlan> _rebuildPlan;
    private readonly Func<RdgFileSource>? _createNewSource;
    private readonly Icon? _ownedIcon;
    private RdpImportPlan _currentPlan;

    private readonly ComboBox _sourceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly ComboBox _groupCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly CheckBox _includeDuplicatesCheckBox = new()
    {
        AutoSize = true,
        Text = "Incluir duplicidades detectadas"
    };
    private readonly ListView _previewList = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        CheckBoxes = true,
        ShowItemToolTips = true
    };
    private readonly Label _summaryLabel = new()
    {
        AutoSize = true,
        Dock = DockStyle.Fill,
        Margin = new Padding(0, 0, 0, 8)
    };
    private readonly Button _importButton = new()
    {
        Text = "Importar",
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(96, 30),
        Padding = new Padding(12, 4, 12, 4),
        Margin = new Padding(8, 0, 0, 0),
        DialogResult = DialogResult.OK
    };
    private readonly Button _cancelButton = new()
    {
        Text = "Cancelar",
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(96, 30),
        Padding = new Padding(12, 4, 12, 4),
        Margin = new Padding(8, 0, 0, 0),
        DialogResult = DialogResult.Cancel
    };
    private bool _suppressItemCheck;
    private bool _updatingCombos;

    public RdpImportPreviewDialog(
        IReadOnlyList<RdgFileSource> availableSources,
        RdpImportPlan initialPlan,
        Func<RdgFileSource, RdgNode, RdpImportPlan> rebuildPlan,
        Icon? icon = null,
        Func<RdgFileSource>? createNewSource = null)
    {
        _availableSources = [.. (availableSources ?? throw new ArgumentNullException(nameof(availableSources)))];
        _currentPlan = initialPlan ?? throw new ArgumentNullException(nameof(initialPlan));
        _rebuildPlan = rebuildPlan ?? throw new ArgumentNullException(nameof(rebuildPlan));
        _createNewSource = createNewSource;

        if (_currentPlan.TargetSource is RdgFileSource initialRdg
            && !_availableSources.Any(s => ReferenceEquals(s, initialRdg)))
        {
            _availableSources.Add(initialRdg);
        }

        Text = "Pré-visualização da Importação RDP";
        if (icon is not null)
        {
            _ownedIcon = (Icon)icon.Clone();
            Icon = _ownedIcon;
        }

        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(900, 540);
        Size = new Size(1040, 620);
        Padding = new Padding(12);

        TableLayoutPanel rootLayout = new()
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4
        };
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        FlowLayoutPanel targetPanel = new()
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        targetPanel.Controls.Add(new Label { Text = "RDG de destino:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        targetPanel.Controls.Add(_sourceCombo);
        targetPanel.Controls.Add(new Label { Text = "Grupo de destino:", AutoSize = true, Margin = new Padding(16, 6, 6, 0) });
        targetPanel.Controls.Add(_groupCombo);
        rootLayout.Controls.Add(targetPanel, 0, 0);

        FlowLayoutPanel optionsPanel = new()
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        optionsPanel.Controls.Add(_includeDuplicatesCheckBox);
        rootLayout.Controls.Add(optionsPanel, 0, 1);

        _previewList.Columns.Add("Conexão", 170);
        _previewList.Columns.Add("Host", 170);
        _previewList.Columns.Add("Porta", 60);
        _previewList.Columns.Add("Grupo de destino", 160);
        _previewList.Columns.Add("Status", 145);
        _previewList.Columns.Add("Motivo / Avisos de Propriedades", 285);
        rootLayout.Controls.Add(_previewList, 0, 2);

        TableLayoutPanel footerPanel = new()
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 10, 0, 0)
        };
        footerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footerPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footerPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footerPanel.Controls.Add(_summaryLabel, 0, 0);

        FlowLayoutPanel buttonsPanel = new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.RightToLeft,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0)
        };
        buttonsPanel.Controls.Add(_cancelButton);
        buttonsPanel.Controls.Add(_importButton);
        footerPanel.Controls.Add(buttonsPanel, 0, 1);
        rootLayout.Controls.Add(footerPanel, 0, 3);

        Controls.Add(rootLayout);
        AcceptButton = _importButton;
        CancelButton = _cancelButton;

        PopulateSourceCombo();
        PopulateGroupCombo(_currentPlan.TargetSource as RdgFileSource ?? _availableSources[0], _currentPlan.TargetContainer);
        BindPlan(_currentPlan);

        _sourceCombo.SelectedIndexChanged += OnSourceSelectionChanged;
        _groupCombo.SelectedIndexChanged += OnGroupSelectionChanged;
        _includeDuplicatesCheckBox.CheckedChanged += OnIncludeDuplicatesChanged;
        _previewList.ItemCheck += OnPreviewItemCheck;
        SizeChanged += (_, _) => UpdateSummaryLabelWrapWidth();

        ThemeManager.ApplyTheme(this);
        UpdateSummaryLabelWrapWidth();
    }

    private void UpdateSummaryLabelWrapWidth()
    {
        int availableWidth = Math.Max(200, ClientSize.Width - Padding.Horizontal - 4);
        _summaryLabel.MaximumSize = new Size(availableWidth, 0);
    }

    public RdpImportPlan CurrentPlan => _currentPlan;

    internal string SummaryText => _summaryLabel.Text;

    internal int PreviewRowCount => _previewList.Items.Count;

    internal Button ImportButtonControl => _importButton;

    internal Button CancelButtonControl => _cancelButton;

    internal void SelectCreateNewSourceOptionForTesting()
    {
        for (int i = 0; i < _sourceCombo.Items.Count; i++)
        {
            if (_sourceCombo.Items[i] is SourceChoice { Source: null })
            {
                _sourceCombo.SelectedIndex = i;
                return;
            }
        }

        throw new InvalidOperationException("Opção '<Novo arquivo RDG...>' não está disponível.");
    }

    internal void SetIncludeDuplicatesForTesting(bool includeDuplicates)
    {
        _includeDuplicatesCheckBox.Checked = includeDuplicates;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ownedIcon?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void PopulateSourceCombo()
    {
        _updatingCombos = true;
        try
        {
            _sourceCombo.Items.Clear();
            foreach (RdgFileSource src in _availableSources)
            {
                _sourceCombo.Items.Add(new SourceChoice(src, src.DisplayName));
            }

            if (_createNewSource is not null)
            {
                _sourceCombo.Items.Add(new SourceChoice(null, "<Novo arquivo RDG...>"));
            }

            int idx = _availableSources.FindIndex(s => ReferenceEquals(s, _currentPlan.TargetSource));
            _sourceCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _updatingCombos = false;
        }
    }

    private void PopulateGroupCombo(RdgFileSource source, RdgNode? preferredNode)
    {
        _updatingCombos = true;
        try
        {
            _groupCombo.Items.Clear();
            List<GroupChoice> choices = [];
            foreach (RdgNode root in source.Roots)
            {
                choices.Add(new GroupChoice(root, $"(Raiz: {source.DisplayName})"));
                CollectGroupChoices(root, string.Empty, choices);
            }

            foreach (GroupChoice choice in choices)
            {
                _groupCombo.Items.Add(choice);
            }

            int selected = preferredNode is not null
                ? choices.FindIndex(c => ReferenceEquals(c.Node.Element, preferredNode.Element))
                : 0;
            _groupCombo.SelectedIndex = selected >= 0 ? selected : 0;
        }
        finally
        {
            _updatingCombos = false;
        }
    }

    private static void CollectGroupChoices(RdgNode parent, string prefix, List<GroupChoice> choices)
    {
        foreach (RdgNode child in parent.Children)
        {
            if (child.Kind == RdgNodeKind.Group)
            {
                string path = string.IsNullOrEmpty(prefix) ? child.Name : $"{prefix} / {child.Name}";
                choices.Add(new GroupChoice(child, path));
                CollectGroupChoices(child, path, choices);
            }
        }
    }

    private void OnSourceSelectionChanged(object? sender, EventArgs e)
    {
        if (_updatingCombos || _sourceCombo.SelectedItem is not SourceChoice choice)
        {
            return;
        }

        RdgFileSource targetSource;
        if (choice.Source is null)
        {
            if (_createNewSource is null)
            {
                return;
            }

            targetSource = _createNewSource();
            _availableSources.Add(targetSource);
            PopulateSourceCombo();
            _updatingCombos = true;
            try
            {
                int newIdx = _availableSources.FindIndex(s => ReferenceEquals(s, targetSource));
                if (newIdx >= 0)
                {
                    _sourceCombo.SelectedIndex = newIdx;
                }
            }
            finally
            {
                _updatingCombos = false;
            }
        }
        else
        {
            targetSource = choice.Source;
        }

        RdgNode? root = targetSource.Roots.FirstOrDefault();
        if (root is null)
        {
            return;
        }

        PopulateGroupCombo(targetSource, root);
        _currentPlan = _rebuildPlan(targetSource, root);
        ApplyIncludeDuplicatesState();
        BindPlan(_currentPlan);
    }

    private void OnGroupSelectionChanged(object? sender, EventArgs e)
    {
        if (_updatingCombos
            || _sourceCombo.SelectedItem is not SourceChoice { Source: not null } sourceChoice
            || _groupCombo.SelectedItem is not GroupChoice groupChoice)
        {
            return;
        }

        _currentPlan = _rebuildPlan(sourceChoice.Source, groupChoice.Node);
        ApplyIncludeDuplicatesState();
        BindPlan(_currentPlan);
    }

    private void OnIncludeDuplicatesChanged(object? sender, EventArgs e)
    {
        ApplyIncludeDuplicatesState();
        BindPlan(_currentPlan);
    }

    private void ApplyIncludeDuplicatesState()
    {
        bool includeDup = _includeDuplicatesCheckBox.Checked;
        foreach (RdpImportPlanItem item in _currentPlan.Items)
        {
            if (item.Status == RdpImportItemStatus.Duplicate)
            {
                item.IncludeInImport = includeDup;
            }
        }
    }

    private void OnPreviewItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_suppressItemCheck || e.Index < 0 || e.Index >= _previewList.Items.Count)
        {
            return;
        }

        if (_previewList.Items[e.Index].Tag is RdpImportPlanItem item)
        {
            if (item.Status is RdpImportItemStatus.Invalid or RdpImportItemStatus.Blocked)
            {
                e.NewValue = CheckState.Unchecked;
                return;
            }

            item.IncludeInImport = e.NewValue == CheckState.Checked;
            UpdateSummaryAndButtons();
        }
    }

    private void BindPlan(RdpImportPlan plan)
    {
        _suppressItemCheck = true;
        _previewList.BeginUpdate();
        try
        {
            _previewList.Items.Clear();
            int limit = Math.Min(plan.Items.Count, MaxRenderedPreviewRows);
            ListViewItem[] rows = new ListViewItem[limit];
            for (int i = 0; i < limit; i++)
            {
                RdpImportPlanItem item = plan.Items[i];
                bool hasWarnings = item.Mapping.UnsupportedInformativeCount > 0 || item.Mapping.SecurityBlockedCount > 0;
                string statusText = item.Status switch
                {
                    RdpImportItemStatus.Ready when hasWarnings => "Válido (com avisos)",
                    RdpImportItemStatus.Ready => "Válido",
                    RdpImportItemStatus.Duplicate => "Duplicidade",
                    RdpImportItemStatus.Blocked => "Bloqueado (incompatível)",
                    _ => "Inválido"
                };
                string details = BuildRowDetails(item);

                ListViewItem lvItem = new(item.DisplayName)
                {
                    Tag = item,
                    Checked = item.IncludeInImport,
                    ToolTipText = BuildItemToolTip(item)
                };
                lvItem.SubItems.Add(item.HostName);
                lvItem.SubItems.Add(item.Status == RdpImportItemStatus.Invalid ? "-" : item.Port.ToString());
                lvItem.SubItems.Add(item.TargetGroupDisplay);
                lvItem.SubItems.Add(statusText);
                lvItem.SubItems.Add(details);
                rows[i] = lvItem;
            }

            if (rows.Length > 0)
            {
                _previewList.Items.AddRange(rows);
            }
        }
        finally
        {
            _previewList.EndUpdate();
            _suppressItemCheck = false;
        }

        UpdateSummaryAndButtons();
    }

    private static string BuildRowDetails(RdpImportPlanItem item)
    {
        if (item.Status is RdpImportItemStatus.Invalid or RdpImportItemStatus.Blocked)
        {
            return item.StatusReason;
        }

        List<string> informativeNames = item.Mapping.Properties
            .Where(p => p.Classification != RdpPropertyClassification.SupportedImported)
            .Select(p => p.PropertyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        List<string> transportTags = [];
        if (item.Mapping.GatewaySettings.Enabled)
        {
            transportTags.Add($"RD Gateway: {item.Mapping.GatewaySettings.HostName}");
        }

        if (!string.IsNullOrEmpty(item.Mapping.RoutingSettings.LoadBalanceInfo))
        {
            transportTags.Add("RD Broker");
        }

        if (item.Mapping.RoutingSettings.UseRedirectionServerName)
        {
            transportTags.Add("Redir. Servidor");
        }

        string gwPrefix = transportTags.Count > 0 ? string.Join(" + ", transportTags) : string.Empty;

        string propsHint = informativeNames.Count > 0
            ? $"Avisos ({string.Join(", ", informativeNames)}{(item.Mapping.UnsupportedInformativeCount + item.Mapping.SecurityBlockedCount > informativeNames.Count ? ", ..." : string.Empty)})"
            : (gwPrefix.Length > 0 ? string.Empty : "Compatível sem ressalvas");

        string combined = gwPrefix.Length > 0 && propsHint.Length > 0
            ? $"{gwPrefix} | {propsHint}"
            : (gwPrefix.Length > 0 ? gwPrefix : propsHint);

        return item.Status == RdpImportItemStatus.Duplicate
            ? $"{item.StatusReason} | {combined}"
            : combined;
    }

    private static string BuildItemToolTip(RdpImportPlanItem item)
    {
        StringBuilder sb = new();
        sb.AppendLine($"{item.DisplayName} ({(string.IsNullOrEmpty(item.HostName) ? "sem host" : $"{item.HostName}:{item.Port}")})");
        sb.AppendLine($"Status: {item.StatusReason}");

        foreach (RdpMappedPropertyInfo prop in item.Mapping.Properties.Where(p => p.Classification != RdpPropertyClassification.SupportedImported).Take(8))
        {
            sb.AppendLine($"- {prop.PropertyName}: {prop.Reason}");
        }

        string text = sb.ToString().TrimEnd();
        return text.Length <= 900 ? text : text[..897] + "...";
    }

    private void UpdateSummaryAndButtons()
    {
        int selectedCount = _currentPlan.Items.Count(i =>
            i.IncludeInImport && i.Status is not (RdpImportItemStatus.Invalid or RdpImportItemStatus.Blocked));
        string truncNote = _currentPlan.Items.Count > MaxRenderedPreviewRows
            ? $" (exibindo {MaxRenderedPreviewRows} de {_currentPlan.Items.Count})"
            : string.Empty;

        _summaryLabel.Text =
            $"Arquivos: {_currentPlan.TotalFilesAnalyzed}{truncNote} | " +
            $"Selecionados: {selectedCount} | " +
            $"Elegíveis: {_currentPlan.EligibleCount} | " +
            $"Duplicidades: {_currentPlan.DuplicateCount} | " +
            $"Bloqueados: {_currentPlan.BlockedCount} | " +
            $"Inválidos: {_currentPlan.InvalidCount} | " +
            $"Avisos informativos: {_currentPlan.UnsupportedInformativeTotal} | " +
            $"Descartadas seg.: {_currentPlan.SecurityBlockedPropertiesTotal}";

        _importButton.Enabled = selectedCount > 0;
    }

    private sealed record SourceChoice(RdgFileSource? Source, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record GroupChoice(RdgNode Node, string Label)
    {
        public override string ToString() => Label;
    }
}
