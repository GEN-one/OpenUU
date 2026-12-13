using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;

namespace OpenUU.Views;

using OpenUU.Shared;

/// <summary>
/// Lets the controlling operator personalise the text painted on the host's privacy-screen
/// overlay (headline + body). Kept deliberately small: two fields, one confirmation button.
/// </summary>
public sealed class PrivacyScreenTextDialog : Window
{
    private readonly WpfTextBox _titleBox;
    private readonly WpfTextBox _subtitleBox;

    public string ResultTitle { get; private set; } = "";
    public string ResultSubtitle { get; private set; } = "";

    public PrivacyScreenTextDialog(string currentTitle, string currentSubtitle)
    {
        Title = L10n.T("proxy.privacy_screen_edit_text");
        Width = 460;
        Height = 340;
        MinWidth = 400;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Background = Brush("CardBg");

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            UseAeroCaptionButtons = false
        });

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int roundPref = Win32Interop.DWMWCP_ROUND;
            Win32Interop.DwmSetWindowAttribute(hwnd, Win32Interop.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
        };

        var root = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // title label
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // title box
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // subtitle label
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // subtitle box
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };

        var heading = new TextBlock
        {
            Text = L10n.T("proxy.privacy_screen_edit_text"),
            FontSize = 15.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(heading, 0);
        header.Children.Add(heading);

        var closeBtn = new WpfButton
        {
            Content = "✕",
            Style = (Style)System.Windows.Application.Current.FindResource("IconActionButtonStyle"),
            Width = 28,
            Height = 26,
        };
        closeBtn.Click += (_, _) => { DialogResult = false; };
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);

        root.Children.Add(header);
        Grid.SetRow(root.Children[0], 0);

        root.Children.Add(MakeLabel(L10n.T("proxy.privacy_screen_text_title")));
        Grid.SetRow(root.Children[1], 1);

        _titleBox = new WpfTextBox
        {
            Text = currentTitle ?? "",
            Margin = new Thickness(0, 6, 0, 14),
            FontSize = 13.5,
            Style = (Style)System.Windows.Application.Current.FindResource("RoundedTextBoxStyle"),
        };
        root.Children.Add(_titleBox);
        Grid.SetRow(root.Children[2], 2);

        root.Children.Add(MakeLabel(L10n.T("proxy.privacy_screen_text_subtitle")));
        Grid.SetRow(root.Children[3], 3);

        _subtitleBox = new WpfTextBox
        {
            Text = currentSubtitle ?? "",
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 13.5,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Style = (Style)System.Windows.Application.Current.FindResource("RoundedTextBoxStyle"),
        };
        root.Children.Add(_subtitleBox);
        Grid.SetRow(root.Children[4], 4);

        var footer = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hint = new TextBlock
        {
            Text = L10n.T("proxy.privacy_screen_text_hint"),
            FontSize = 11,
            Foreground = Brush("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 14, 0),
        };
        Grid.SetColumn(hint, 0);
        footer.Children.Add(hint);

        var cancelBtn = new WpfButton
        {
            Content = L10n.T("btn.cancel"),
            Style = (Style)System.Windows.Application.Current.FindResource("SecondaryButtonStyle"),
            Margin = new Thickness(0, 0, 10, 0),
        };
        cancelBtn.Click += (_, _) => { DialogResult = false; };
        Grid.SetColumn(cancelBtn, 1);
        footer.Children.Add(cancelBtn);

        var okBtn = new WpfButton
        {
            Content = L10n.T("btn.confirm"),
            Style = (Style)System.Windows.Application.Current.FindResource("PrimaryButtonStyle"),
            IsDefault = true,
        };
        okBtn.Click += (_, _) =>
        {
            ResultTitle = _titleBox.Text.Trim();
            ResultSubtitle = _subtitleBox.Text.Trim();
            DialogResult = true;
        };
        Grid.SetColumn(okBtn, 2);
        footer.Children.Add(okBtn);

        root.Children.Add(footer);
        Grid.SetRow(root.Children[5], 5);

        Content = root;
        Loaded += (_, _) => { _titleBox.Focus(); _titleBox.SelectAll(); };
    }

    private static SolidColorBrush Brush(string key) =>
        (SolidColorBrush)System.Windows.Application.Current.FindResource(key);

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brush("TextPrimary"),
        Margin = new Thickness(0, 16, 0, 0),
    };
}
