using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DwgView.Core;

namespace DwgView.App;

/// <summary>
/// Datum's window. The corner bar stays up from the start of an open until <see cref="DwgCanvas.FirstFrame"/>.
/// After a successful open the corner is empty. A failed open leaves the error there.
/// </summary>
public partial class MainWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x1A, 0x1A, 0x1A));
    static readonly SolidColorBrush Warn = new(Color.FromRgb(0x8A, 0x3B, 0x32));

    int _load;

    public MainWindow()
    {
        InitializeComponent();
        View.FirstFrame += DrawingReady;
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]) && !args[1].StartsWith("--", StringComparison.Ordinal))
        {
            Opened += (_, _) => Load(args[1]);
        }
    }

    void FitClicked(object? sender, RoutedEventArgs e) => View.FitMain();

    void LayersToggled(object? sender, RoutedEventArgs e) => LayerCard.IsVisible = LayerButton.IsChecked == true;

    void LayerCardWheel(object? sender, PointerWheelEventArgs e) => e.Handled = true;

    async void OpenClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open DWG",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("DWG") { Patterns = ["*.dwg", "*.DWG"] }]
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is string path)
        {
            Load(path);
        }
    }

    async void Load(string path)
    {
        var ticket = ++_load;
        var name = System.IO.Path.GetFileName(path);
        var previousName = FileName.Text;
        var previousForeground = FileName.Foreground;
        FileName.Text = name;
        FileName.Foreground = Ink;
        ShowOpening();
        DwgScene scene;
        try
        {
            scene = await Task.Run(() => DwgScene.Load(path));
        }
        catch (Exception ex)
        {
            if (ticket == _load)
            {
                HideOpening();
                FileName.Text = previousName;
                FileName.Foreground = previousForeground;
                Status.Foreground = Warn;
                Status.Text = "Could not open " + name + ". " + ex.Message;
                Status.IsVisible = true;
            }

            return;
        }

        if (ticket != _load)
        {
            return;
        }

        FileName.Text = scene.Name;
        FillLayers(scene);
        FillPages(scene);
        View.SetScene(scene, scene.Layers.Select(layer => layer.Visible).ToArray(), ticket);
    }

    void ShowOpening()
    {
        Status.Text = "";
        Status.IsVisible = false;
        OpenProgress.IsIndeterminate = true;
        OpenProgress.IsVisible = true;
    }

    void HideOpening()
    {
        OpenProgress.IsVisible = false;
        OpenProgress.IsIndeterminate = false;
    }

    void DrawingReady(int openId)
    {
        if (openId == _load)
        {
            HideOpening();
        }
    }

    void FillPages(DwgScene scene)
    {
        PageTabs.Children.Clear();
        PageBar.IsVisible = scene.Pages.Length > 1;
        for (var i = 0; i < scene.Pages.Length; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = scene.Pages[i].Name,
                Classes = { "page" }
            };
            if (i == 0)
            {
                button.Classes.Add("on");
            }

            button.Click += (_, _) => SelectPage(index);
            PageTabs.Children.Add(button);
        }
    }

    void SelectPage(int index)
    {
        for (var i = 0; i < PageTabs.Children.Count; i++)
        {
            if (PageTabs.Children[i] is not Button button)
            {
                continue;
            }

            var selected = i == index;
            var on = button.Classes.Contains("on");
            if (selected && !on)
            {
                button.Classes.Add("on");
            }
            else if (!selected && on)
            {
                button.Classes.Remove("on");
            }
        }

        View.SetPage(index);
    }

    void FillLayers(DwgScene scene)
    {
        LayerList.Items.Clear();
        LayerCount.Text = scene.Layers.Length.ToString();
        LayerEmpty.IsVisible = scene.Layers.Length == 0;
        var visible = scene.Layers.Select(layer => layer.Visible).ToArray();
        for (var i = 0; i < scene.Layers.Length; i++)
        {
            var index = i;
            var on = visible[i];
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = Swatch(scene.Layers[i].Argb),
                Opacity = on ? 1 : 0.45,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = scene.Layers[i].Name,
                Margin = new Avalonia.Thickness(8, 0, 8, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            };
            var content = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("12,*") };
            Grid.SetColumn(label, 1);
            content.Children.Add(dot);
            content.Children.Add(label);
            var box = new CheckBox
            {
                Content = content,
                IsChecked = on,
                Classes = { "layer" }
            };
            if (!on)
            {
                box.Classes.Add("off");
            }

            box.IsCheckedChanged += (_, _) =>
            {
                var shown = box.IsChecked == true;
                visible[index] = shown;
                dot.Opacity = shown ? 1 : 0.45;
                if (shown)
                {
                    box.Classes.Remove("off");
                }
                else
                {
                    box.Classes.Add("off");
                }

                View.SetVisible(visible);
            };
            LayerList.Items.Add(box);
        }
    }

    static IBrush Swatch(int argb)
    {
        var red = (byte)(argb >> 16);
        var green = (byte)(argb >> 8);
        var blue = (byte)argb;
        if (red > 235 && green > 235 && blue > 235)
        {
            return new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
        }

        return new SolidColorBrush(Color.FromRgb(red, green, blue));
    }
}
