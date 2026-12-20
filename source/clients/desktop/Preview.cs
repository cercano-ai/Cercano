using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;

partial class Workspace
{
    sealed record Preview(string Name, Bitmap? Image)
    {
        public double Scale;
    }
    sealed class PreviewState
    {
        public List<Preview> Items=[];
        public Preview? Active;
        public bool Visible;
    }
    readonly Dictionary<int,PreviewState> previews=[];
    PreviewState Current=>previews.TryGetValue(chat,out var state)?state:previews[chat]=new();
    readonly Preview sourcePreview=new("palette.go",null);
    readonly SelectableTextBlock source=new(){Text=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"palette.go")),
        Foreground=Ink(Gold),FontFamily="Menlo, Consolas, monospace",FontSize=13};
    readonly StackPanel previewTabs=Stack(true,1);
    readonly TextBlock empty=Label("Select an image or file");
    readonly ScrollViewer viewport=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Auto};
    readonly Border toolbar=new();
    Grid BuildPreview()
    {
        var tools=Stack(true,3,ActionButton("Fit",()=>Zoom(0)),ActionButton("100%",()=>Zoom(1)),
            ActionButton("−",()=>Scale(.8)),ActionButton("+",()=>Scale(1.25)));
        toolbar.Child=Box(Layout("*,Auto",true,dimensions,tools),Surface,6);
        viewport.Content=new Grid{Children={picture,source,empty}};
        var strip=new ScrollViewer{Content=previewTabs,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled};
        var right=Layout("52,*,Auto",false,Box(strip,Surface,8),Box(viewport,"Canvas",14),toolbar);
        right.SizeChanged+=(_,_)=>{if(picture.Source!=null && double.IsNaN(picture.Width))Zoom(0);};
        return right;
    }
    void TogglePreview()
    {
        Current.Visible=showPreview=!showPreview;
        ResizePanes();
    }
    void OpenPreview(Preview item)
    {
        if(!Current.Items.Contains(item))Current.Items.Add(item);
        Current.Active=item;
        if(!showPreview)TogglePreview();
        Current.Visible=true;
        RenderPreview();
    }
    void RenderPreview()
    {
        var active=Current.Active;
        previewTabs.Children.Clear();
        if(active==null)previewTabs.Children.Add(Label("  Preview"));
        foreach(var item in Current.Items)
        {
            bool selected=item==active;
            var b=ActionButton(item.Name,()=>OpenPreview(item),selected?Gold:Muted);
            b.MaxWidth=155;
            ((TextBlock)b.Content!).TextTrimming=Avalonia.Media.TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(b,item.Name);
            var row=Stack(true,0,b,IconButton(External,"Open "+item.Name+" externally",()=>OpenExternal(item),selected?Gold:Muted),
                IconButton(CloseIcon,"Close "+item.Name+" tab",()=>CloseTab(item)));
            previewTabs.Children.Add(new Border{Child=row,BorderBrush=Ink(selected?Orange:"Transparent"),BorderThickness=new(0,0,0,2)});
            if(selected)Avalonia.Threading.Dispatcher.UIThread.Post(()=>b.BringIntoView());
        }
        viewport.Offset=default;
        picture.Source=active?.Image;
        source.IsVisible=active==sourcePreview;
        empty.IsVisible=active==null;
        toolbar.IsVisible=picture.IsVisible=active?.Image!=null;
        if(active?.Image is {} bitmap)
        {
            dimensions.Text=$"{bitmap.PixelSize.Width} × {bitmap.PixelSize.Height}";
            Zoom(active.Scale);
        }
    }
    void CloseTab(Preview item)
    {
        int index=Current.Items.IndexOf(item);
        Current.Items.Remove(item);
        if(Current.Active==item)Current.Active=Current.Items.ElementAtOrDefault(Math.Max(0,index-1));
        RenderPreview();
    }
    DirectoryInfo? exports;
    async void OpenExternal(Preview item)
    {
        try
        {
            exports??=Directory.CreateTempSubdirectory("Cercano-");
            var path=Path.Combine(exports.FullName,Guid.NewGuid().ToString("N")+(item.Image==null?".txt":".png"));
            if(item.Image is {} image)image.Save(path, new PngBitmapEncoderOptions());
            else File.WriteAllText(path,source.Text);
            var file=await StorageProvider.TryGetFileFromPathAsync(new Uri(path));
            if(file==null || !await Launcher.LaunchFileAsync(file))notice.Text="No external viewer";
        }
        catch(Exception){notice.Text="Cannot open externally";}
    }
    void ClearExports()
    {
        try{exports?.Delete(true);}
        catch(IOException){}
        catch(UnauthorizedAccessException){}
    }
}
