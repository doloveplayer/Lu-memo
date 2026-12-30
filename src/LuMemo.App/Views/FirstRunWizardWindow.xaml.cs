using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LuMemo.App.Services;
using LuMemo.Core.Storage;
using Microsoft.Win32;

namespace LuMemo.App.Views;

public partial class FirstRunWizardWindow : Window
{
    private readonly string _portablePath;

    public FirstRunWizardWindow()
    {
        InitializeComponent();

        _portablePath = WorkspaceBootstrap.GetPortableWorkspacePath();
        CustomPathBox.Text = WorkspaceBootstrap.GetDefaultCustomWorkspacePath();
        PortablePathPreview.Text = _portablePath;

        LoadBrandIcon();
        UpdateThemeToggleVisual();
        UpdateModeCardVisuals();

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    public string SelectedWorkspacePath { get; private set; } = "";
    public bool IsPortableSelected { get; private set; }
    public bool CreateStarterNotes { get; private set; } = true;
    public bool EnableAutoStart { get; private set; }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateThemeToggleVisual();
        UpdateModeCardVisuals();
    }

    private void UpdateThemeToggleVisual()
    {
        if (ThemeToggleLabel == null || ThemeToggleIcon == null)
            return;

        bool dark = ThemeManager.IsDarkActive;
        ThemeToggleLabel.Text = dark ? "浅色" : "深色";
        if (TryFindResource(dark ? "IconSun" : "IconMoon") is Geometry geo)
            ThemeToggleIcon.Data = geo;
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.Apply(ThemeManager.IsDarkActive ? "light" : "dark");
    }

    private void LoadBrandIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/LuMemo.ico", UriKind.Absolute);
            var bmp = BitmapFrame.Create(uri);
            BrandIconImage.Source = bmp;
            Icon = bmp;
        }
        catch { }
    }

    private void UpdateModeCardVisuals()
    {
        if (CustomModeCard == null || PortableModeCard == null)
            return;

        bool custom = CustomModeRadio.IsChecked == true;
        var accentBg = ThemeManager.GetBrush("AccentBg", "#E8F2FF");
        var brandPrimary = ThemeManager.GetBrush("BrandPrimary", "#007AFF");
        var idleBg = ThemeManager.GetBrush("BgSubtle", "#F2F2F7");
        var idleBorder = ThemeManager.GetBrush("BorderDefault", "#E5E5EA");

        CustomModeCard.Background = custom ? accentBg : idleBg;
        CustomModeCard.BorderBrush = custom ? brandPrimary : idleBorder;
        CustomModeCard.BorderThickness = new Thickness(custom ? 1.5 : 1);
        CustomPathRow.Opacity = custom ? 1.0 : 0.52;
        CustomPathRow.IsEnabled = custom;

        PortableModeCard.Background = !custom ? accentBg : idleBg;
        PortableModeCard.BorderBrush = !custom ? brandPrimary : idleBorder;
        PortableModeCard.BorderThickness = new Thickness(!custom ? 1.5 : 1);
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e) => UpdateModeCardVisuals();

    private void CustomModeCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox or System.Windows.Controls.Button)
            return;
        CustomModeRadio.IsChecked = true;
    }

    private void PortableModeCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        PortableModeRadio.IsChecked = true;
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        CustomModeRadio.IsChecked = true;
        var dlg = new OpenFolderDialog
        {
            Title = "选择 Lu-memo 工作区目录",
            InitialDirectory = Directory.Exists(CustomPathBox.Text.Trim())
                ? CustomPathBox.Text.Trim()
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            CustomPathBox.Text = dlg.FolderName;
            ErrorBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        bool isPortable = PortableModeRadio.IsChecked == true;
        string chosen = isPortable ? _portablePath : CustomPathBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(chosen))
        {
            ShowError("请指定一个有效的本地文件夹路径。");
            return;
        }

        try
        {
            string fullPath = Path.GetFullPath(chosen);
            Directory.CreateDirectory(fullPath);

            // Verify directory is writable before committing selection
            string probe = Path.Combine(fullPath, $".lumemo-write-probe-{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            SelectedWorkspacePath = fullPath;
            IsPortableSelected = isPortable;
            CreateStarterNotes = CreateStartersCheck.IsChecked == true;
            EnableAutoStart = AutoStartCheck.IsChecked == true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError($"无法在该目录创建或写入工作区，请更换其他有写入权限的路径：\n{ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.Button)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
