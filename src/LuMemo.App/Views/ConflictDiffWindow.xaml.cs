using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LuMemo.App.Controls;
using LuMemo.App.Services;

namespace LuMemo.App.Views;

public enum ConflictResolutionChoice
{
    Cancel,
    KeepLocal,
    UseExternal
}

public partial class ConflictDiffWindow : Window
{
    private bool _syncingScroll;

    public ConflictDiffWindow(string noteTitle, string localMarkdown, string externalMarkdown)
    {
        InitializeComponent();

        TitleText.Text = $"⚠️ 冲突版本差异对比 — {noteTitle}";
        RenderSideBySideDiff(localMarkdown, externalMarkdown);
    }

    public ConflictResolutionChoice Resolution { get; private set; } = ConflictResolutionChoice.Cancel;

    private void RenderSideBySideDiff(string localText, string externalText)
    {
        var leftLines = localText.Replace("\r\n", "\n").Split('\n');
        var rightLines = externalText.Replace("\r\n", "\n").Split('\n');

        var aligned = ComputeAlignedDiff(leftLines, rightLines);

        int diffCount = aligned.Count(r => r.IsDifferent);
        DiffSummaryText.Text = $"共 {aligned.Count} 行对齐视图，检测到 {diffCount} 处行级差异（高亮行）。";

        bool dark = ThemeManager.IsDarkActive;
        var localDiffBg = RichTextMarkdownConverter.BrushFromHex(dark ? "#3B2610" : "#FEF3C7");
        var extDiffBg = RichTextMarkdownConverter.BrushFromHex(dark ? "#133524" : "#DCFCE7");
        var emptyBg = RichTextMarkdownConverter.BrushFromHex(dark ? "#1B2130" : "#F1F5F9");
        var monoFont = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI");
        var lineNumFg = ThemeManager.GetBrush("TextSubtle", "#94A3B8");
        var textFg = ThemeManager.GetBrush("TextBody", "#1E293B");

        foreach (var row in aligned)
        {
            LeftLinesPanel.Children.Add(BuildLineRow(
                row.LeftLineNumber,
                row.LeftText,
                row.IsDifferent ? (row.LeftText == null ? emptyBg : localDiffBg) : Brushes.Transparent,
                monoFont, lineNumFg, textFg));

            RightLinesPanel.Children.Add(BuildLineRow(
                row.RightLineNumber,
                row.RightText,
                row.IsDifferent ? (row.RightText == null ? emptyBg : extDiffBg) : Brushes.Transparent,
                monoFont, lineNumFg, textFg));
        }
    }

    private static Border BuildLineRow(int? lineNum, string? text, Brush bg, FontFamily font, Brush numFg, Brush textFg)
    {
        var grid = new Grid { MinHeight = 20 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var numBlock = new TextBlock
        {
            Text = lineNum?.ToString() ?? "",
            FontFamily = font,
            FontSize = 11,
            Foreground = numFg,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(numBlock, 0);
        grid.Children.Add(numBlock);

        var textBlock = new TextBlock
        {
            Text = text ?? "",
            FontFamily = font,
            FontSize = 12,
            Foreground = textFg,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(2, 1, 8, 1)
        };
        Grid.SetColumn(textBlock, 1);
        grid.Children.Add(textBlock);

        return new Border { Background = bg, Child = grid };
    }

    private sealed record AlignedDiffRow(int? LeftLineNumber, string? LeftText, int? RightLineNumber, string? RightText, bool IsDifferent);

    /// <summary>
    /// Simple LCS-backed line aligner (falls back to linear index alignment for very large files &gt; 600 lines).
    /// </summary>
    private static List<AlignedDiffRow> ComputeAlignedDiff(string[] left, string[] right)
    {
        var rows = new List<AlignedDiffRow>();
        if (left.Length > 600 || right.Length > 600)
        {
            int max = Math.Max(left.Length, right.Length);
            for (int i = 0; i < max; i++)
            {
                string? l = i < left.Length ? left[i] : null;
                string? r = i < right.Length ? right[i] : null;
                rows.Add(new AlignedDiffRow(
                    l != null ? i + 1 : null, l,
                    r != null ? i + 1 : null, r,
                    !string.Equals(l, r, StringComparison.Ordinal)));
            }
            return rows;
        }

        int m = left.Length;
        int n = right.Length;
        var dp = new int[m + 1, n + 1];
        for (int i = m - 1; i >= 0; i--)
        {
            for (int j = n - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(left[i], right[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        int li = 0, ri = 0;
        while (li < m || ri < n)
        {
            if (li < m && ri < n && string.Equals(left[li], right[ri], StringComparison.Ordinal))
            {
                rows.Add(new AlignedDiffRow(li + 1, left[li], ri + 1, right[ri], false));
                li++;
                ri++;
            }
            else if (li < m && ri < n && dp[li + 1, ri] == dp[li, ri + 1])
            {
                // Paired modification on same position
                rows.Add(new AlignedDiffRow(li + 1, left[li], ri + 1, right[ri], true));
                li++;
                ri++;
            }
            else if (li < m && (ri == n || dp[li + 1, ri] >= dp[li, ri + 1]))
            {
                rows.Add(new AlignedDiffRow(li + 1, left[li], null, null, true));
                li++;
            }
            else
            {
                rows.Add(new AlignedDiffRow(null, null, ri + 1, right[ri], true));
                ri++;
            }
        }

        return rows;
    }

    private void LeftScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_syncingScroll) return;
        _syncingScroll = true;
        RightScroll.ScrollToVerticalOffset(e.VerticalOffset);
        _syncingScroll = false;
    }

    private void RightScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_syncingScroll) return;
        _syncingScroll = true;
        LeftScroll.ScrollToVerticalOffset(e.VerticalOffset);
        _syncingScroll = false;
    }

    private void KeepLocal_Click(object sender, RoutedEventArgs e)
    {
        Resolution = ConflictResolutionChoice.KeepLocal;
        DialogResult = true;
    }

    private void UseExternal_Click(object sender, RoutedEventArgs e)
    {
        Resolution = ConflictResolutionChoice.UseExternal;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Resolution = ConflictResolutionChoice.Cancel;
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelButton_Click(sender, e);
        }
    }
}
