using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LuMemo.App.Services;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Storage;

namespace LuMemo.App.Views;

public partial class SnapshotHistoryWindow : Window
{
    private readonly WorkspaceController _controller;
    private NoteDocument _doc;

    public SnapshotHistoryWindow(WorkspaceController controller, NoteDocument doc)
    {
        _controller = controller;
        _doc = doc;
        InitializeComponent();

        HeaderTitleText.Text = $"🕒 断点快照 — {doc.Title}";
        HeaderSubText.Text = $"单篇滚动保留最近 {_controller.Config.Recovery.MaxSnapshotsPerNote} 份快照（存于 recovery/snapshots/）";
        RefreshSnapshots();
    }

    public NoteDocument? RestoredDocument { get; private set; }

    private void RefreshSnapshots()
    {
        SnapshotsListPanel.Children.Clear();
        var items = _controller.Store.ListSnapshots(_doc.Id);

        if (items.Count == 0)
        {
            SnapshotsListPanel.Children.Add(new TextBlock
            {
                Text = "当前便笺尚未保存过断点快照。\n可在上方输入可选备注后点击「📸 保存新快照」留存阶段断点。",
                Foreground = ThemeManager.GetBrush("TextSubtle", "#94A3B8"),
                FontSize = 12.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 48, 12, 0)
            });
            return;
        }

        foreach (var snap in items)
            SnapshotsListPanel.Children.Add(BuildSnapshotRow(snap));
    }

    private Border BuildSnapshotRow(NoteSnapshotInfo snap)
    {
        var card = new Border
        {
            Background = ThemeManager.GetBrush("BgSubtle", "#FAFBFD"),
            BorderBrush = ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var row = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);

        var diffBtn = new Button
        {
            Content = "并排对比",
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 11.5,
            Background = ThemeManager.GetBrush("BgWindow", "#FFFFFF"),
            Foreground = ThemeManager.GetBrush("TextSecondary", "#475569"),
            BorderBrush = ThemeManager.GetBrush("BorderOuter", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        diffBtn.Click += (_, _) => CompareWithCurrent(snap);
        actions.Children.Add(diffBtn);

        var restoreBtn = new Button
        {
            Content = "恢复此快照",
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Background = ThemeManager.GetBrush("AccentBg", "#EFF6FF"),
            Foreground = ThemeManager.GetBrush("AccentText", "#1D4ED8"),
            BorderBrush = ThemeManager.GetBrush("AccentBorder", "#BFDBFE"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        restoreBtn.Click += (_, _) => RestoreSnapshotInteractive(snap);
        actions.Children.Add(restoreBtn);

        row.Children.Add(actions);

        var info = new StackPanel();
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleLine.Children.Add(new TextBlock
        {
            Text = snap.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeManager.GetBrush("TextPrimary", "#0F172A")
        });

        if (!string.IsNullOrWhiteSpace(snap.Label))
        {
            titleLine.Children.Add(new Border
            {
                Background = ThemeManager.GetBrush("AccentBg", "#EFF6FF"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = snap.Label,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeManager.GetBrush("AccentText", "#1D4ED8")
                }
            });
        }
        info.Children.Add(titleLine);

        info.Children.Add(new TextBlock
        {
            Text = $"{snap.FileName} · {FormatSize(snap.SizeBytes)}",
            FontSize = 11,
            Foreground = ThemeManager.GetBrush("TextMuted", "#64748B"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        row.Children.Add(info);
        card.Child = row;
        return card;
    }

    private void CreateSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        string? label = string.IsNullOrWhiteSpace(SnapshotLabelBox.Text) ? null : SnapshotLabelBox.Text.Trim();
        var created = _controller.SaveNoteSnapshot(_doc, label);
        SnapshotLabelBox.Clear();
        StatusText.Text = $"已保存快照：{created.FileName}";
        RefreshSnapshots();
    }

    private void CompareWithCurrent(NoteSnapshotInfo snap)
    {
        string currentText = FrontMatterCodec.Serialize(_doc);
        string snapText = _controller.Store.ReadSnapshotContent(snap.FullPath);
        string snapTitle = string.IsNullOrWhiteSpace(snap.Label)
            ? $"历史快照 ({snap.CreatedAt:MM-dd HH:mm:ss})"
            : $"历史快照 · {snap.Label} ({snap.CreatedAt:MM-dd HH:mm})";

        var diff = new ConflictDiffWindow(
            _doc.Title,
            currentText,
            snapText,
            dialogHeading: $"🕒 快照差异对比 — {_doc.Title}",
            leftColumnHeader: "当前最新版本",
            rightColumnHeader: snapTitle,
            useRightLabel: "恢复右侧快照版本",
            footerHint: "恢复前会自动将当前版本备份至 recovery/ 目录。",
            showKeepLeftButton: false)
        {
            Owner = this
        };

        if (diff.ShowDialog() == true && diff.Resolution == ConflictResolutionChoice.UseExternal)
            RestoreSnapshotInteractive(snap, skipConfirm: true);
    }

    private void RestoreSnapshotInteractive(NoteSnapshotInfo snap, bool skipConfirm = false)
    {
        if (!skipConfirm)
        {
            var res = MessageBox.Show(
                $"确定将「{_doc.Title}」回滚到快照 {snap.CreatedAt:yyyy-MM-dd HH:mm:ss} 吗？\n当前内容会自动备份至 recovery/。",
                "恢复断点快照",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
                return;
        }

        var restored = _controller.RestoreNoteSnapshot(_doc, snap.FullPath);
        _doc = restored;
        RestoredDocument = restored;
        DialogResult = true;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F2} MB"
    };

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
