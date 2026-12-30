using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LuMemo.App.Services;

namespace LuMemo.App.Views;

public enum ConflictResolutionChoice
{
    Cancel,
    KeepLocal,
    UseExternal
}

public sealed class DiffLineVm
{
    public required string LineNumber { get; init; }
    public required string Text { get; init; }
    public required Brush Background { get; init; }
}

/// <summary>
/// Virtualized side-by-side diff viewer computing aligned diffs off the UI thread.
/// Supports both concurrent-conflict resolution and snapshot-vs-current comparison.
/// </summary>
public partial class ConflictDiffWindow : Window
{
    private static readonly SolidColorBrush DarkLocalDiffBg = FreezeHex("#332611");
    private static readonly SolidColorBrush LightLocalDiffBg = FreezeHex("#FFF7E6");
    private static readonly SolidColorBrush DarkExtDiffBg = FreezeHex("#123020");
    private static readonly SolidColorBrush LightExtDiffBg = FreezeHex("#EAF9EE");
    private static readonly SolidColorBrush DarkEmptyBg = FreezeHex("#1E1E21");
    private static readonly SolidColorBrush LightEmptyBg = FreezeHex("#EFEFF4");

    private readonly string _leftMarkdown;
    private readonly string _rightMarkdown;
    private ScrollViewer? _leftScrollViewer;
    private ScrollViewer? _rightScrollViewer;
    private bool _syncingScroll;
    private bool _closed;

    public ConflictDiffWindow(
        string noteTitle,
        string leftMarkdown,
        string rightMarkdown,
        string? dialogHeading = null,
        string? leftColumnHeader = null,
        string? rightColumnHeader = null,
        string? keepLeftLabel = null,
        string? useRightLabel = null,
        string? footerHint = null,
        bool showKeepLeftButton = true)
    {
        _leftMarkdown = leftMarkdown;
        _rightMarkdown = rightMarkdown;
        InitializeComponent();

        TitleText.Text = dialogHeading ?? $"冲突版本差异对比 — {noteTitle}";
        if (leftColumnHeader != null) LeftHeaderText.Text = leftColumnHeader;
        if (rightColumnHeader != null) RightHeaderText.Text = rightColumnHeader;
        if (keepLeftLabel != null) KeepLocalBtn.Content = keepLeftLabel;
        if (useRightLabel != null) UseExternalBtn.Content = useRightLabel;
        if (footerHint != null) FooterHintText.Text = footerHint;
        if (!showKeepLeftButton) KeepLocalBtn.Visibility = Visibility.Collapsed;

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
        Loaded += (_, _) => BeginComputeDiffAsync(_leftMarkdown, _rightMarkdown);
    }

    public ConflictResolutionChoice Resolution { get; private set; } = ConflictResolutionChoice.Cancel;

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!_closed)
            BeginComputeDiffAsync(_leftMarkdown, _rightMarkdown);
    }

    private static SolidColorBrush FreezeHex(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private async void BeginComputeDiffAsync(string leftText, string rightText)
    {
        bool dark = ThemeManager.IsDarkActive;
        var localDiffBg = dark ? DarkLocalDiffBg : LightLocalDiffBg;
        var extDiffBg = dark ? DarkExtDiffBg : LightExtDiffBg;
        var emptyBg = dark ? DarkEmptyBg : LightEmptyBg;

        var (leftItems, rightItems, totalRows, diffCount) = await Task.Run(() =>
        {
            var leftLines = leftText.Replace("\r\n", "\n").Split('\n');
            var rightLines = rightText.Replace("\r\n", "\n").Split('\n');
            var aligned = ComputeAlignedDiff(leftLines, rightLines);

            var lList = new List<DiffLineVm>(aligned.Count);
            var rList = new List<DiffLineVm>(aligned.Count);
            int diffs = 0;

            foreach (var row in aligned)
            {
                if (row.IsDifferent) diffs++;
                lList.Add(new DiffLineVm
                {
                    LineNumber = row.LeftLineNumber?.ToString() ?? "",
                    Text = row.LeftText ?? "",
                    Background = row.IsDifferent ? (row.LeftText == null ? emptyBg : localDiffBg) : Brushes.Transparent
                });
                rList.Add(new DiffLineVm
                {
                    LineNumber = row.RightLineNumber?.ToString() ?? "",
                    Text = row.RightText ?? "",
                    Background = row.IsDifferent ? (row.RightText == null ? emptyBg : extDiffBg) : Brushes.Transparent
                });
            }

            return (lList, rList, aligned.Count, diffs);
        });

        if (_closed)
            return;

        DiffSummaryText.Text = $"共 {totalRows} 行对齐视图，检测到 {diffCount} 处行级差异（高亮行）。";
        LeftDiffList.ItemsSource = leftItems;
        RightDiffList.ItemsSource = rightItems;
    }

    private sealed record AlignedDiffRow(int? LeftLineNumber, string? LeftText, int? RightLineNumber, string? RightText, bool IsDifferent);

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

    private void LeftDiffList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_syncingScroll || e.VerticalChange == 0)
            return;
        _rightScrollViewer ??= FindScrollViewer(RightDiffList);
        if (_rightScrollViewer == null)
            return;

        _syncingScroll = true;
        _rightScrollViewer.ScrollToVerticalOffset(e.VerticalOffset);
        _syncingScroll = false;
    }

    private void RightDiffList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_syncingScroll || e.VerticalChange == 0)
            return;
        _leftScrollViewer ??= FindScrollViewer(LeftDiffList);
        if (_leftScrollViewer == null)
            return;

        _syncingScroll = true;
        _leftScrollViewer.ScrollToVerticalOffset(e.VerticalOffset);
        _syncingScroll = false;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv)
            return sv;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null)
                return found;
        }
        return null;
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
