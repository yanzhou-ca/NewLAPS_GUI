using System.IO;
using System.Windows.Media;
using System.Xml.Linq;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class XamlPresentationTests
{
    private static readonly XNamespace Presentation =
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml =
        "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void MainWindow_AllowsResizingForLongDnsAndStatusText()
    {
        XDocument window = LoadXaml("MainWindow.xaml");

        Assert.Equal("CanResize", (string?)window.Root?.Attribute("ResizeMode"));
    }

    [Fact]
    public void MainWindow_ResizableContentScrollsAndHasMinimumWidth()
    {
        // A user resize switches SizeToContent to Manual; later growth must stay reachable.
        XDocument window = LoadXaml("MainWindow.xaml");
        XElement root = window.Root!;
        XElement scroller = Assert.Single(root.Elements(Presentation + "ScrollViewer"));

        Assert.NotNull((string?)root.Attribute("MinWidth"));
        Assert.Equal("Auto", (string?)scroller.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)scroller.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("RootGrid", (string?)Assert.Single(scroller.Elements(Presentation + "Grid")).Attribute(Xaml + "Name"));
    }

    [Fact]
    public void QueryProgress_HasAccessibleName()
    {
        XDocument window = LoadXaml("MainWindow.xaml");
        XElement progress = Assert.Single(window.Descendants(Presentation + "ProgressBar"));

        Assert.Equal("True", (string?)progress.Attribute("IsIndeterminate"));
        Assert.Equal("Operation in progress", (string?)progress.Attribute("AutomationProperties.Name"));
    }

    [Fact]
    public void SearchGlyph_HasAccessibleNameAndKeepsFocusUnderline()
    {
        XDocument fluent = LoadXaml(Path.Combine("Themes", "Fluent.xaml"));
        XElement textBoxStyle = Assert.Single(
            fluent.Descendants(Presentation + "Style"),
            style => (string?)style.Attribute(Xaml + "Key") == "FluentTextBoxStyle");
        XElement searchGlyph = Assert.Single(
            textBoxStyle.Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute(Xaml + "Name") == "SearchIcon");
        XElement underline = Assert.Single(
            textBoxStyle.Descendants(Presentation + "Border"),
            element => (string?)element.Attribute(Xaml + "Name") == "Underline");
        XElement focusTrigger = Assert.Single(
            textBoxStyle.Descendants(Presentation + "Trigger"),
            trigger => (string?)trigger.Attribute("Property") == "IsKeyboardFocused"
                && (string?)trigger.Attribute("Value") == "True");

        Assert.Equal("Search", (string?)searchGlyph.Attribute("AutomationProperties.Name"));
        Assert.Equal("{StaticResource AccentBrush}", (string?)underline.Attribute("Background"));
        Assert.Contains(
            focusTrigger.Descendants(Presentation + "Setter"),
            setter => (string?)setter.Attribute("TargetName") == "Underline"
                && (string?)setter.Attribute("Property") == "Visibility"
                && (string?)setter.Attribute("Value") == "Visible");
    }

    [Theory]
    [InlineData("Theme.Light.xaml", "#FFFFFF", "#767676")]
    [InlineData("Theme.Dark.xaml", "#333333", "#8A8A8A")]
    public void RestingControlBorder_MeetsThreeToOneContrastAgainstControlFill(
        string themeFile, string expectedFill, string expectedBorder)
    {
        XDocument theme = LoadXaml(Path.Combine("Themes", themeFile));
        string fill = BrushColor(theme, "ControlFillBrush");
        string border = BrushColor(theme, "ControlBorderBrush");

        Assert.Equal(expectedFill, fill);
        Assert.Equal(expectedBorder, border);
        Assert.InRange(ContrastRatio(ParseColor(fill), ParseColor(border)), 3.0, 21.0);
    }

    private static string BrushColor(XDocument document, string key)
    {
        XElement brush = Assert.Single(
            document.Descendants(Presentation + "SolidColorBrush"),
            element => (string?)element.Attribute(Xaml + "Key") == key);
        return (string)brush.Attribute("Color")!;
    }

    private static Color ParseColor(string hex)
    {
        string value = hex.StartsWith("#", StringComparison.Ordinal) ? hex.Substring(1) : hex;
        if (value.Length != 6)
        {
            throw new ArgumentException($"Expected a six-digit RGB color, got '{hex}'.", nameof(hex));
        }

        return Color.FromRgb(
            Convert.ToByte(value.Substring(0, 2), 16),
            Convert.ToByte(value.Substring(2, 2), 16),
            Convert.ToByte(value.Substring(4, 2), 16));
    }

    private static double ContrastRatio(Color first, Color second)
    {
        double firstLuminance = RelativeLuminance(first);
        double secondLuminance = RelativeLuminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05)
            / (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte component)
        {
            double channel = component / 255.0;
            return channel <= 0.04045
                ? channel / 12.92
                : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R)
            + 0.7152 * Linearize(color.G)
            + 0.0722 * Linearize(color.B);
    }

    private static XDocument LoadXaml(string relativePath)
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
            && !File.Exists(Path.Combine(directory.FullName, "NewLapsGui.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("Could not locate the repository solution directory.");
        }

        string path = Path.Combine(directory.FullName, "src", "NewLapsGui.App", relativePath);
        return XDocument.Load(path);
    }
}
