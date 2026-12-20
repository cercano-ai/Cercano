using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;

class App : Application
{
    [STAThread]
    static void Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>();
        bool daylight = args.Contains("--daylight");
        args = args.Where(arg => arg != "--daylight").ToArray();
        if (args is ["--render" or "--render-settings", var path])
        {
            builder.UseSkia().UseHeadless(new() { UseHeadlessDrawing = false }).SetupWithoutStarting();
            Workspace.SetDaylight(daylight);
            var demo = new Workspace();
            demo.Show();
            if (args[0] == "--render-settings")
            {
                demo.RenderSettings(path);
                return;
            }
            using var frame = demo.CaptureRenderedFrame();
            frame!.Save(path, new PngBitmapEncoderOptions());
            demo.CheckNavigation();
            return;
        }
        builder.AfterSetup(_ => Workspace.SetDaylight(daylight)).UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#BDF000") };
        fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Color.Parse("#1E7A3C") };
        Styles.Add(fluent);
        // The template already applies 50% opacity to the placeholder.
        Resources.ThemeDictionaries[ThemeVariant.Dark] = new ResourceDictionary { ["TextControlPlaceholderForeground"] = Brushes.White };
        Resources.ThemeDictionaries[ThemeVariant.Light] = new ResourceDictionary { ["TextControlPlaceholderForeground"] = Brushes.Black };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Workspace();
        base.OnFrameworkInitializationCompleted();
    }
}

partial class Workspace : Window
{
    static TextBlock Label(string text, string color=Muted, double size=13) => new()
    {
        Text=text, Foreground=Ink(color), FontFamily="Menlo, Consolas, monospace",
        FontSize=size, VerticalAlignment=VerticalAlignment.Center
    };
    static Control Prose(string text, string color="Body") => new SelectableTextBlock
    {
        Text=text, FontSize=16, LineHeight=25, Foreground=Ink(color), TextWrapping=TextWrapping.Wrap
    };
    static Button ActionButton(string title, Action click, string color=Muted, string bg="Transparent")
    {
        var button=new Button {Content=Label(title,color), Background=Ink(bg), Padding=new(10,7), CornerRadius=new(5)};
        button.Click+=(_,_)=>click();
        return button;
    }
    static StackPanel Stack(bool horizontal, double gap, params Control[] items)
    {
        var stack=new StackPanel {Orientation=horizontal?Orientation.Horizontal:Orientation.Vertical,Spacing=gap};
        foreach(var item in items) stack.Children.Add(item);
        return stack;
    }
    static Border Box(Control content,string bg, double pad=0) =>
        new(){Child=content,Background=Ink(bg),Padding=new(pad)};
    static Grid Layout(string tracks,bool columns,params Control[] items)
    {
        var grid=new Grid();
        if(columns) grid.ColumnDefinitions=new(tracks);
        else grid.RowDefinitions=new(tracks);
        for(int i=0;i<items.Length;i++)
        {
            if(columns) Grid.SetColumn(items[i],i);
            else Grid.SetRow(items[i],i);
            grid.Children.Add(items[i]);
        }
        return grid;
    }

    readonly Bitmap sample=new(Path.Combine(AppContext.BaseDirectory,"hero-tui.png"));
    readonly Image picture=new(){Stretch=Stretch.Uniform};
    readonly TextBlock dimensions=Label(""), notice=Label("LOCAL DEMO",Cyan,12);
    readonly StackPanel projects=new(){Spacing=5}, tabs=Stack(true,4);
    readonly WrapPanel attachments=new();
    readonly Border body=new(), lower=new();
    readonly Grid shell;
    readonly List<TextBox> editors=[CreateEditor(),CreateEditor(),CreateEditor()];
    TextBox editor=>editors[chat];
    static TextBox CreateEditor()=>new(){AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,PlaceholderText="Message Cercano…",
        MinHeight=68,MaxHeight=170,FontSize=16,Background=Ink(Surface),BorderThickness=new(0)};
    readonly List<StackPanel> logs=[new(){Spacing=18},new(){Spacing=18},new(){Spacing=18}];
    readonly List<string> titles=["Desktop workspace","Attachment lifecycle","Keyboard shortcuts"];
    readonly Dictionary<(int,int),ScrollViewer> views=[];
    int chat,tab;
    bool showPreview=true;

    public Workspace()
    {
        using (var icon = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Cercano.Desktop.Study/Icons/Cercano.png")))
            Icon = new WindowIcon(icon);
        Title="Cercano  ·  Design study";
        Width=1440; Height=860; MinWidth=1060; MinHeight=650;
        Background=Ink(Deep);
        shell=BuildWorkspace();
        workspaceView=Layout("50,*",false,BuildHeader(),shell);
        Content=new Grid { Children={ workspaceView, settingsView } };
        KeyDown+=SettingsShortcut;
        Closed+=(_,_)=>ClearExports();
        logs[0].Spacing=16;
        logs[0].Children.Add(Prompt("Check the desktop layout against this TUI and export a screenshot.",[(sample,"hero-tui.png")]));
        logs[0].Children.Add(Stack(false,6,Label("▒▒  CERCANO",Orange,15),
            Prose("The colors match. I’ll check the keyboard shortcuts and export the preview."),
            ActionButton("✓  Read   theme/palette.go  ↗",()=>OpenPreview(sourcePreview),"Success")));
        logs[0].Children.Add(Message(Severity.Info,"Info",
            "Key bindings finished checking 12 shortcuts. All 12 passed."));
        logs[0].Children.Add(Message(Severity.Warning,"Retrying export",
            "The export folder didn’t respond. Trying again in 5 seconds."));
        logs[0].Children.Add(Message(Severity.Error,"Export failed",
            "Permission denied writing to exports/desktop.png. Choose a writable folder."));
        logs[1].Children.Add(Prose("What happens to a screenshot when I resume a conversation?"));
        logs[1].Children.Add(Prose("Restore it by attachment ID when available. Keep its place in the message if the original is missing.",Gold));
        logs[2].Children.Add(Prose("Which shortcuts should the editor own?"));
        logs[2].Children.Add(Prose("Let the platform handle selection, word movement, undo and clipboard text. Scope any send shortcut to the composer.",Gold));
        foreach(var input in editors) input.AddHandler(KeyDownEvent, OnEditorKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddChat("Cercano","Model routing","Review the primary, secondary, and local model routes.");
        AddChat("Developer docs","Image input guide","Document supported image formats and paste behavior.");
        AddChat("Developer docs","CLI reference","Update the command reference.");
        Select(0,0);
        OpenPreview(sourcePreview);
        Inspect(sample,"hero-tui.png");
    }
    public void CheckNavigation()
    {
        editor.Text="draft ↗";
        var initial = isDaylight;
        SetDaylight(!initial);
        if (Background != Ink(Deep) || ((SolidColorBrush)Background!).Color != Color.Parse(initial ? "#1A1A1A" : "#FBF3E0"))
            throw new InvalidOperationException("Theme switch failed");
        SetDaylight(initial);
        Select(0,1);
        Select(0,2);
        Select(0,0);
        if(editor.Text!="draft ↗" || picture.Source!=sample || !showPreview) throw new InvalidOperationException();
        Select(1,0);
        if(!string.IsNullOrEmpty(editor.Text) || showPreview) throw new InvalidOperationException();
        Select(0,0);
        if (RecentChats.First() != 1 || RecentChats.Count(id => id == 1) != 1)
            throw new InvalidOperationException("Recents order or duplicate");
        if(editor.Text!="draft ↗") throw new InvalidOperationException();
        Send();
        if(!string.IsNullOrEmpty(editor.Text)) throw new InvalidOperationException();
        Zoom(1);
        TogglePreview();
        SetNavigation(Navigation.Hidden);
        SetNavigation(Navigation.Popout);
        UpdateLayout();
        if(sidebar.Bounds.Width<260 || shell.ColumnDefinitions[0].ActualWidth!=0) throw new InvalidOperationException("Sidebar overlay");
        SetNavigation(Navigation.Docked);
        TogglePreview();
        if(Current.Items.Count!=2 || picture.Width!=sample.PixelSize.Width) throw new InvalidOperationException();
        OpenPreview(sourcePreview);
        if(!source.IsVisible || Current.Items.Count!=2) throw new InvalidOperationException();
        NewChat("Developer docs");
        if (RecentChats.First() != chat) throw new InvalidOperationException("New chat missing from Recents");
        TogglePin(chat);
        if (RecentChats.Contains(chat)) throw new InvalidOperationException("Pinned chat duplicated in Recents");
        if(recap.IsVisible || !pinned.Contains(chat) || Current.Items.Count!=0) throw new InvalidOperationException();
        Select(0,0);
        if(!recap.IsVisible || Current.Active!=sourcePreview) throw new InvalidOperationException();
    }
    void Inspect(Bitmap bitmap,string name)
    {
        OpenPreview(Current.Items.FirstOrDefault(x=>x.Image==bitmap) ?? new Preview(name,bitmap));
    }
    void Scale(double factor){if(picture.Source!=null) Zoom(Math.Clamp(picture.Bounds.Width*factor/((Bitmap)picture.Source!).PixelSize.Width,.05,6));}
    void Zoom(double scale)
    {
        if(picture.Source is not Bitmap bitmap)return;
        Current.Active!.Scale=scale;
        var size=bitmap.PixelSize;
        picture.Width=scale==0?double.NaN:size.Width*scale;
        picture.Height=scale==0?double.NaN:size.Height*scale;
        picture.MaxWidth=scale==0?Math.Max(100,shell.ColumnDefinitions[4].ActualWidth-32):double.PositiveInfinity;
    }
    Button Thumbnail(Bitmap bitmap,string name)
    {
        var b=ActionButton("",()=>Inspect(bitmap,name));
        b.Content=Stack(true,10,new Image{Source=bitmap,Width=96,Height=58},Label(name.Length>24?name[..21]+"…":name,"Attachment"));
        return b;
    }
    Control Prompt(string text,List<(Bitmap Image,string Name)> images)
    {
        var block=Stack(false,8,Label("▶ YOU",Lime,12));
        if(text.Length>0) block.Children.Add(Prose(text,"Strong"));
        foreach(var item in images) block.Children.Add(Thumbnail(item.Image,item.Name));
        return Box(block,Navy,14);
    }
    void Select(int next,int agent)
    {
        if(next!=chat)
        {
            chat=next;
            recentlyOpened.Remove(chat);
            recentlyOpened.Insert(0, chat);
            showPreview=Current.Visible;
            ResizePanes();
            RenderPreview();
        }
        tab=agent;
        RefreshSidebar();
        tabs.Children.Clear();
        string[] names=["Main","⠹ Image preview","✓ Key bindings"];
        for(int i=0;i<(chat==0?3:1);i++)
        {
            int id=i;
            var b=ActionButton(names[i],()=>Select(chat,id),i==tab?Gold:i==1?Cyan:i==2?Lime:Muted);
            b.BorderBrush=Ink(i==tab?Orange:"Transparent");b.BorderThickness=new(0,0,0,2);
            tabs.Children.Add(b);
        }
        if(!views.TryGetValue((chat,tab),out var view))
        {
            var log=tab==0?logs[chat]:Stack(false,18,Label(names[tab],tab==1?Cyan:Lime,16),
                Prose(tab==1?"Inspect the image attachment path and identify what the desktop needs to render.":"Review text editing shortcuts and conflicts with terminal input."),
                Label(tab==1?"✓  Read  vision-input.md":"✓  Read  textarea bindings",Lime),
                Prose(tab==1?"The model gets an image ID. The preview needs access to the underlying pixels. I’m checking how the client can load those on resume.":"Use a multiline native editor. Enter inserts a line break. Command or Control + Enter submits the draft. Leave word selection, undo and redo to the editor.",Gold),
                Thumbnail(sample,"hero-tui.png"));
            views[(chat,tab)]=view=new ScrollViewer{Content=Box(log,Deep,24)};
        }
        body.Child=view;
        ShowRecap();
        lower.Child=null;
        if(tab!=0) lower.Child=Box(Layout("*,Auto",true,Label("Observation only"),ActionButton("Return to Main ↗",()=>Select(chat,0),Gold)),Surface,14);
        else
        {
            if(editor.Parent is Panel p)p.Children.Clear();
            if(attachments.Parent is Panel a)a.Children.Clear();
            var actions=Layout("*,Auto",true,ActionButton("+ Image",Pick,Cyan),
                ActionButton(OperatingSystem.IsMacOS()?"Send  ⌘↵":"Send  Ctrl ↵",Send,Deep,Gold));
            lower.Child=new Border{Margin=new(20,8,20,18),Background=Ink(Surface),Padding=new(12),
                BorderBrush=Ink(Lime),BorderThickness=new(0,2,0,0),Child=Stack(false,4,attachments,editor,actions)};
            Refresh();
        }
    }
    readonly List<(int Owner,Bitmap Image,string Name)> files=[];
    void Refresh()
    {
        attachments.Children.Clear();
        foreach(var f in files.Where(f=>f.Owner==chat))
            attachments.Children.Add(Stack(true,2,Thumbnail(f.Image,f.Name),ActionButton("×",()=>{files.Remove(f);Refresh();})));
    }
    async void Pick()
    {
        int owner=chat;
        var results=await StorageProvider.OpenFilePickerAsync(new(){Title="Attach image",FileTypeFilter=[FilePickerFileTypes.ImageAll]});
        if(results.Count==0)return;
        try
        {
            await using var stream=await results[0].OpenReadAsync();
            var bitmap=new Bitmap(stream);
            files.Add((owner,bitmap,results[0].Name));
            if(chat==owner){Refresh();Inspect(bitmap,results[0].Name);}
        }
        catch(Exception){notice.Text="Cannot open image";}
    }
    async void OnEditorKey(object? sender,KeyEventArgs e)
    {
        if(e.KeyModifiers!=(OperatingSystem.IsMacOS()?KeyModifiers.Meta:KeyModifiers.Control))return;
        if(e.Key==Key.Enter){e.Handled=true;Send();}
        if(e.Key==Key.V && Clipboard is {} clipboard)
        {
            int owner=chat;
            try
            {
                if(await clipboard.TryGetBitmapAsync() is {} bitmap)
                {
                    files.Add((owner,bitmap,"Clipboard.png"));
                    if(owner==chat){Refresh();Inspect(bitmap,"Clipboard.png");}
                }
            }
            catch(Exception){notice.Text="Clipboard unavailable";}
        }
    }
    void Send()
    {
        var items=files.Where(f=>f.Owner==chat).Select(f=>(f.Image,f.Name)).ToList();
        if(items.Count==0 && string.IsNullOrWhiteSpace(editor.Text))return;
        if(titles[chat]=="New chat")
        {
            titles[chat]=string.IsNullOrWhiteSpace(editor.Text)?items[0].Name:editor.Text.Trim().Split('\n')[0];
            RefreshSidebar();
        }
        logs[chat].Children.Add(Prompt(editor.Text??"",items));
        files.RemoveAll(f=>f.Owner==chat);
        Refresh();editor.Text="";
        var view=views[(chat,0)];
        Avalonia.Threading.Dispatcher.UIThread.Post(view.ScrollToEnd,Avalonia.Threading.DispatcherPriority.Background);
    }
}
