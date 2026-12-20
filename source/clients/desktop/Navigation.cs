using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Automation;

partial class Workspace
{
    const string Left="M2 3H22V21H2Z M9 3V21", Right="M2 3H22V21H2Z M15 3V21",
        Pop="M2 4H16V20H2Z M12 12H23 M19 8L23 12L19 16",
        Pin="M8 3H16L15 10L19 14V15H5V14L9 10Z M12 15V22",
        CloseIcon="M6 6L18 18 M18 6L6 18",
        Plus="M12 4V20 M4 12H20", External="M13 3H21V11 M21 3L10 14 M10 5H3V21H19V14";
    static Button IconButton(string path,string hint,Action click,string color=Muted)
    {
        var b=ActionButton("",click);
        int size = path switch
        {
            CloseIcon => 9,
            Pin or External => 11,
            Plus => 12,
            _ => 14
        };
        int target = path == CloseIcon ? 25 : 31;
        b.Padding = new((target - size) / 2.0);
        b.Content = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(path), Stroke = Ink(color), StrokeThickness = 1.3,
            Stretch = Stretch.Uniform, Width = size, Height = size
        };
        ToolTip.SetTip(b,hint);
        AutomationProperties.SetName(b,hint);
        return b;
    }

    enum Navigation { Docked, Hidden, Popout }
    Navigation navigation;
    readonly List<string> groups=["Cercano","Cercano","Cercano"];
    readonly HashSet<int> pinned=[0,4];
    readonly HashSet<string> collapsed=[];
    // Seed the prototype with sample conversation history, newest first.
    readonly List<int> recentlyOpened = [0, 2, 5, 1];
    IEnumerable<int> RecentChats => recentlyOpened.Where(id => !pinned.Contains(id)).Take(8);
    readonly TextBox search=new(){Watermark="Search chats",FontSize=14,Background=Ink(Deep),BorderThickness=new(0)};
    readonly TextBlock heading=Label("",Muted,13);
    readonly Border sidebar=new(){Background=Ink("Sidebar"),Padding=new(12),ClipToBounds=true};
    readonly Border navButton=new(), previewButton=new();
    GridSplitter Split()=>new(){Background=Ink(Line),ResizeDirection=GridResizeDirection.Columns,ResizeBehavior=GridResizeBehavior.PreviousAndNext};
    Grid BuildWorkspace()
    {
        search.TextChanged+=(_,_)=>RefreshSidebar();
        var create=ActionButton("＋  New chat",()=>NewChat(groups[chat]),Gold,"Create");
        create.HorizontalAlignment=HorizontalAlignment.Stretch;
        var settings=ActionButton("",ShowSettings);
        settings.Content=Stack(true,10,new Avalonia.Controls.Shapes.Path{
            Data=Geometry.Parse("M2 6H8 M12 6H22 M2 17H13 M17 17H22 M8 3H12V9H8Z M13 14H17V20H13Z"),
            Stroke=Ink(Muted),StrokeThickness=1.3,Stretch=Stretch.Uniform,Width=13,Height=13,Margin=new(2)},Label("Settings","Strong"));
        sidebar.Child=Layout("Auto,*,Auto",false,Stack(false,10,create,search),
            new ScrollViewer{Content=projects},settings);
        var center=Layout("52,*,Auto,Auto",false,Box(tabs,Surface,8),body,recap,lower);
        var grid=Layout("266,3,*,3,424",true,sidebar,Split(),center,Split(),BuildPreview());
        grid.RowDefinitions=new("*,34");
        grid.ColumnDefinitions[0].MinWidth=220;
        grid.ColumnDefinitions[2].MinWidth=462;
        grid.ColumnDefinitions[4].MinWidth=298;
        Grid.SetRowSpan(sidebar,2);
        Grid.SetRowSpan(grid.Children[1],2);
        Control ModelSlot(int number, string role, string model)
        {
            var slot = Stack(true, 0, Label($"{number}:", Cyan), Label(model, Lime));
            ToolTip.SetTip(slot, $"{role} · {model}");
            AutomationProperties.SetName(slot, $"{role} model {model}");
            return slot;
        }
        var status=Box(Layout("*,Auto",true,Stack(true,10,Label("ctx"),Label("▰▰▰▱▱▱▱▱",Gold),Label("27.8k",Lime),Label("/ 128k")),
            Stack(true,10,ModelSlot(1,"Primary","gpt-6-astra"),Label("│",Line),
                ModelSlot(2,"Secondary","glm-4.5-air"),Label("│",Line),ModelSlot(3,"Local","qwen3:8b"))),Surface,7);
        Grid.SetColumn(status,2); Grid.SetColumnSpan(status,3);Grid.SetRow(status,1);
        grid.Children.Add(status);
        grid.SizeChanged+=(_,_)=>FitPanes(grid);
        return grid;
    }
    void FitPanes(Grid grid)
    {
        if(grid.Bounds.Width<=0 || !showPreview)return;
        var columns=grid.ColumnDefinitions;
        double available=grid.Bounds.Width-columns[0].Width.Value-468;
        if(columns[4].Width.Value>available)
            columns[4].Width=new GridLength(Math.Max(298,available));
    }

    Control BuildHeader()
    {
        UpdateIcons();
        heading.TextTrimming=TextTrimming.CharacterEllipsis;
        return Box(Layout("Auto,*,Auto",true,
            Stack(true,5,navButton,IconButton(Pop,"Toggle floating sidebar",()=>SetNavigation(navigation==Navigation.Popout?Navigation.Hidden:Navigation.Popout)),
                Label("  ▒▒ CERCANO   ",Orange,17)),heading,
            Stack(true,14,notice,Label("│",Line),previewButton)),Deep,8);
    }
    void UpdateIcons()
    {
        bool docked=navigation==Navigation.Docked;
        navButton.Child=IconButton(Left,docked?"Hide sidebar":"Dock sidebar",()=>SetNavigation(docked?Navigation.Hidden:Navigation.Docked),docked?Gold:Muted);
        previewButton.Child=IconButton(Right,showPreview?"Hide preview":"Show preview",TogglePreview,showPreview?Gold:Muted);
    }
    void SetNavigation(Navigation mode)
    {
        navigation=mode;
        bool floating=mode==Navigation.Popout;
        Grid.SetColumnSpan(sidebar,floating?5:1);
        sidebar.ZIndex=floating?5:0;
        sidebar.Width=floating?280:double.NaN;
        sidebar.HorizontalAlignment=floating?HorizontalAlignment.Left:HorizontalAlignment.Stretch;
        sidebar.BorderBrush=Ink(Line);
        sidebar.BorderThickness=new(0,0,floating?1:0,0);
        ResizePanes();
    }
    double leftWidth=266,rightWidth=424;
    void ResizePanes()
    {
        void Set(int index,int divider,bool visible,double minimum,ref double width)
        {
            var col=shell.ColumnDefinitions[index];
            if(col.Width.Value>0 && !visible)width=col.Width.Value;
            col.MinWidth=visible?minimum:0;
            if(!visible || col.Width.Value==0)col.Width=new GridLength(visible?width:0);
            shell.Children[divider].IsVisible=visible;
            shell.ColumnDefinitions[divider].Width=new GridLength(visible?3:0);
        }
        Set(0,1,navigation==Navigation.Docked,220,ref leftWidth);
        Set(4,3,showPreview,298,ref rightWidth);
        sidebar.IsVisible=navigation!=Navigation.Hidden;
        shell.Children[4].IsVisible=showPreview;
        FitPanes(shell);
        UpdateIcons();
    }

    void AddChat(string group,string title,string? text=null)
    {
        groups.Add(group);titles.Add(title);
        var input=CreateEditor();
        input.FontSize=editor.FontSize;
        input.AddHandler(KeyDownEvent,OnEditorKey,Avalonia.Interactivity.RoutingStrategies.Tunnel);
        editors.Add(input);
        var log=new StackPanel{Spacing=18};
        if(text!=null)log.Children.Add(Prose(text));
        logs.Add(log);
    }
    void Choose(int id)
    {
        Select(id,0);
        if(navigation==Navigation.Popout)SetNavigation(Navigation.Hidden);
    }
    void NewChat(string group)
    {
        search.Text="";
        collapsed.Remove(group);
        AddChat(group,"New chat");
        Choose(titles.Count-1);
        editor.Focus();
    }
    void TogglePin(int id)
    {
        if(!pinned.Remove(id))pinned.Add(id);
        RefreshSidebar();
    }
    void RefreshSidebar()
    {
        heading.Text=groups[chat]+"  /  "+titles[chat];
        projects.Children.Clear();
        var query=search.Text?.Trim()??"";
        var ids=Enumerable.Range(0,titles.Count).Where(i=>(groups[i]+" "+titles[i]).Contains(query,StringComparison.OrdinalIgnoreCase)).ToList();
        void Section(string name)
        {
            var label=Label(name,Muted,11);
            label.Margin=new(10,22,0,5);
            projects.Children.Add(label);
        }
        void Row(int id)
        {
            bool selected=id==chat, pin=pinned.Contains(id);
            var b=ActionButton(titles[id],()=>Choose(id),selected?"Strong":"Chat");
            b.HorizontalAlignment=HorizontalAlignment.Stretch;
            ((TextBlock)b.Content!).TextTrimming=TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(b,groups[id]+" / "+titles[id]+
                (summaries.TryGetValue(id,out var summary)?"\n"+summary:""));
            var row=Box(Layout("*,Auto",true,b,IconButton(Pin,pin?"Unpin chat":"Pin chat",()=>TogglePin(id),pin?Gold:"Pin")),selected?"Selected":"Transparent");
            row.CornerRadius=new(5);
            projects.Children.Add(row);
        }
        if(ids.Any(pinned.Contains))
        {
            Section("PINNED");
            foreach(int id in ids.Where(pinned.Contains))Row(id);
        }
        Section("PROJECTS");
        foreach(var group in groups.Distinct())
        {
            var members=ids.Where(i=>groups[i]==group).Reverse().ToList();
            if(members.Count==0)continue;
            bool folded=collapsed.Contains(group)&&query.Length==0;
            projects.Children.Add(Layout("*,Auto",true,ActionButton((folded?"›  ":"⌄  ")+group,()=>{
                if(!collapsed.Remove(group))collapsed.Add(group);
                RefreshSidebar();
            },Gold),IconButton(Plus,"New chat in "+group,()=>NewChat(group))));
            if(!folded)foreach(int id in members.Where(i=>!pinned.Contains(i)))Row(id);
        }
        if (query.Length == 0)
        {
            Section("RECENTS");
            foreach (int id in RecentChats) Row(id);
            if (!RecentChats.Any()) projects.Children.Add(Label(" No recent chats"));
        }
        if(ids.Count==0)projects.Children.Add(Label(" No matching chats"));
    }
    void ShowSettings()
    {
        var size=new Slider{Minimum=12,Maximum=24,Value=editor.FontSize,TickFrequency=1,IsSnapToTickEnabled=true};
        size.ValueChanged+=(_,_)=>{foreach(var input in editors)input.FontSize=size.Value;};
        var dialog=new Window{Title="Cercano settings",Width=365,Height=272,CanResize=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var theme = new ComboBox
        {
            ItemsSource = new[] { "cr4k3r_j4x", "Daylight" },
            SelectedIndex = isDaylight ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        theme.SelectionChanged += (_, _) => SetDaylight(theme.SelectedIndex == 1);
        dialog.Content=Box(Stack(false,12,Label("Theme",Gold),theme,Label("Composer font size",Gold),size,ActionButton("Done",dialog.Close)),Deep,20);
        _=dialog.ShowDialog(this);
    }
}
