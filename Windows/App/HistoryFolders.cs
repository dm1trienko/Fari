using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private readonly TextBlock total=Txt("",12,Palette.Secondary);
    private void UpdateTotals() => total.Text = host.LibraryBytes.HasValue ? Ui.Size(host.LibraryBytes.Value) : "";

    private void BuildFolders()
    {
        CancelDrag();
        destinations.Clear();
        if (total.Parent is Panel old) old.Children.Remove(total);
        var body=Stack(4);
        var pane=GridOf("*","*,Auto",8);
        pane.Put(Scroll(body));
        void AddGroup(Group kind,string name,Control icon,int count)
        {
            var b=ActionButton(name,"history.group."+kind,()=>ShowGroup(kind),quiet:true);
            b.HorizontalAlignment=HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            b.MinHeight=37;
            b.Padding=new Thickness(10,6);
            bool on=group==kind;
            b.Background=on?Palette.Selection:Brushes.Transparent;
            var line=GridOf("20,*,Auto",space:8);
            line.Put(icon);
            line.Put(Txt(name,13,on?Palette.Accent:Palette.Ink,on),1);
            line.Put(Txt(count.ToString(),11,on ? Palette.Accent : Palette.Secondary),2);
            b.Content=line;
            if (kind is Group.Pinned or Group.Inbox) destinations[b]=(kind,null);
            body.Children.Add(b);
        }
        AddGroup(Group.All,"Все записи",Icon(Symbol.Wave),catalog.Count);
        AddGroup(Group.Pinned,"Закрепленные",Ui.Drawing("pin",size:16),catalog.Count(r=>r.Pinned));
        AddGroup(Group.Inbox,"Без папки",Ui.Drawing("inbox",size:16),catalog.Count(r=>!r.FolderId.HasValue || folders.All(f=>f.Id!=r.FolderId)));
        var label=GridOf("*,Auto");
        label.Margin=new Thickness(10,14,2,2);
        label.Put(Txt("Папки",13,Palette.Secondary,true));
        label.Put(Ui.Glyph("history.folder.add","Создать папку","folderPlus",()=>host.Guard(()=>CreateFolder(null)),size:16),1);
        body.Children.Add(label);
        if (folders.Count==0)
            body.Children.Add(ActionButton("Создать папку","history.folder.first",()=>host.Guard(()=>CreateFolder(null)),
                Symbol.Add,quiet:true,tint:Palette.Accent));
        else
        {
            void Tree(Guid? parent,int depth)
            {
                foreach (var f in folders.Where(f=>f.ParentId==parent).OrderBy(f=>f.Name,StringComparer.CurrentCultureIgnoreCase))
                {
                    bool nested=folders.Any(x=>x.ParentId==f.Id);
                    bool open=!closedFolders.Contains(f.Id);
                    bool on=group==Group.Folder && folder==f.Id;
                    var row=GridOf("Auto,*,Auto");
                    row.Background=on?Palette.Selection:Brushes.Transparent;
                    if (nested)
                    {
                        var arrow=IconButton(Symbol.Down,open?"Свернуть":"Развернуть","folder.toggle."+f.Id,()=>
                        {
                            if (!closedFolders.Add(f.Id)) closedFolders.Remove(f.Id);
                            BuildFolders();
                        });
                        if (!open) arrow.Content=Ui.Drawing("forward",size:10);
                        arrow.Width=23;
                        arrow.Margin=new Thickness(Math.Min(46,12*depth),0,0,0);
                        row.Put(arrow);
                    }
                    var target=ActionButton(f.Name,"folder."+f.Id,()=>ShowGroup(Group.Folder,f.Id),quiet:true);
                    target.Padding=new Thickness(2,5);
                    target.Margin=new Thickness(nested?0:Math.Min(48,9+12*depth),0,0,0);
                    target.HorizontalAlignment=HorizontalAlignment.Stretch;
                    target.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                    var title=GridOf("18,*",space:7);
                    title.Put(Ui.Drawing("folder",on ? Palette.Accent : Palette.Secondary,15));
                    title.Put(Txt(f.Name,13,on?Palette.Accent:Palette.Ink,on),1);
                    target.Content=title;
                    destinations[target]=(Group.Folder,f.Id);
                    ToolTip.SetTip(target,host.Library.FolderPath(f.Id));
                    row.Put(target,1);
                    var menu=IconButton(Symbol.Menu,"Настроить папку","folder.menu."+f.Id,()=>{});
                    menu.Click+=(_,_)=>FolderMenu(menu,f);
                    row.Put(menu,2);
                    body.Children.Add(new Border { CornerRadius=new CornerRadius(8),ClipToBounds=true,Child=row });
                    if (nested && open) Tree(f.Id,depth+1);
                }
            }
            Tree(null,0);
        }

        var import=ActionButton("Импорт аудио…","history.import",()=>host.Guard(()=>ImportAsync(false)),quiet:true);
        import.Content=Row(10,Ui.Drawing("download",size:15),Txt("Импорт аудио…"));
        var split=IconButton(Symbol.Menu,"Разделить стерео на две дорожки","history.import.menu",()=>{});
        split.Click+=(_,_)=>Ui.Menu(split,(p,close)=>
        {
            p.Children.Add(Ui.Option("import.stereo","Разделить левый и правый каналы",()=>
            {
                close(); host.Guard(()=>ImportAsync(true));
            }));
            p.Children.Add(Note("Из одного стереофайла получатся две дорожки. Исходный файл останется на месте."));
        },310);
        var actions=GridOf("*,Auto","Auto,Auto");
        actions.Put(import); actions.Put(split,1);
        var storage=ActionButton("Хранение","history.storage",host.OpenCleanup,quiet:true);
        storage.Content=Row(10,Ui.Drawing("disk",size:15),Txt("Хранение",13,Palette.Secondary));
        actions.Put(storage,0,1);
        UpdateTotals();
        actions.Put(total,1,1);
        pane.Put(Stack(9,Rule(),actions),0,1);
        folderHost.Child=pane;
    }

    private void FolderMenu(Button anchor,RecorderFolder owner)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            void Add(string id,string text,Func<Task> work) => p.Children.Add(Ui.Option(id,text,()=>
            { close(); host.Guard(work); }));
            Add("folder.nest","Создать вложенную папку",()=>CreateFolder(owner.Id));
            Add("folder.rename","Переименовать",async ()=>
            {
                var name=await Ui.Ask(Owner,"Переименовать папку",null,"Сохранить",owner.Name);
                if (string.IsNullOrWhiteSpace(name)) return;
                host.Library.SetFolder(owner with {Name=name});
                host.ReloadCatalog();
            });
            var move=Ui.Tool("folder.move","Переместить",button=>Ui.Menu(button,(menu,finish)=>
            {
                void Place(Guid? id)
                {
                    finish(); close();
                    host.Guard(()=>
                    {
                        host.Library.SetFolder(owner with { ParentId=id });
                        if (id.HasValue) closedFolders.Remove(id.Value);
                        host.ReloadCatalog(); return Task.CompletedTask;
                    });
                }
                menu.Children.Add(Ui.Option("folder.root","На верхний уровень",()=>Place(null),owner.ParentId==null));
                foreach (var f in host.Folders.Where(f=>!Within(f.Id,owner.Id)))
                    menu.Children.Add(Ui.Option("folder.parent."+f.Id,f.Path,()=>Place(f.Id),owner.ParentId==f.Id));
            }));
            p.Children.Add(move);
            p.Children.Add(Rule());
            Add("folder.remove","Удалить пустую папку",async ()=>
            {
                if (await Ui.Ask(Owner,"Удалить папку?",owner.Name,"Удалить")==null) return;
                host.Library.RemoveFolder(owner.Id);
                host.ForgetFolder(owner.Id);
                host.ReloadCatalog();
            });
        });
    }

    private void ShowFolderPopup(Control anchor)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            void Add(string name,Group mode,Guid? id=null) =>
                p.Children.Add(Ui.Option("filter."+mode+id,name,()=>{ close(); ShowGroup(mode,id); },group==mode && folder==id));
            Add("Все записи",Group.All); Add("Закрепленные",Group.Pinned); Add("Без папки",Group.Inbox);
            p.Children.Add(Rule());
            foreach (var f in host.Folders) Add(f.Path,Group.Folder,f.Id);
            p.Children.Add(Ui.Option("filter.create","Создать папку",()=>{close();host.Guard(()=>CreateFolder(folder));},icon:Symbol.Add));
            p.Children.Add(Ui.Option("filter.import","Импорт аудио…",()=>{close();host.Guard(()=>ImportAsync(false));}));
            p.Children.Add(Ui.Option("filter.channels","Разделить каналы стерео…",()=>{close();host.Guard(()=>ImportAsync(true));}));
            p.Children.Add(Ui.Option("filter.storage","Записи в корзине",()=>{close();host.OpenCleanup();}));
        });
    }

    private async Task CreateFolder(Guid? parent)
    {
        if (!host.LibraryAvailable) throw new IOException("Сначала открой библиотеку в настройках.");
        var name=await Ui.Ask(Owner,"Новая папка",parent!=null ? host.Library.FolderPath(parent) : null,"Создать","");
        if (string.IsNullOrWhiteSpace(name)) return;
        var f=new RecorderFolder { Name=name,ParentId=parent };
        host.Library.SetFolder(f);
        if (parent!=null) closedFolders.Remove(parent.Value);
        host.ReloadCatalog();
        ShowGroup(Group.Folder,f.Id);
    }

    internal async Task ImportAsync(bool stereo)
    {
        if (!host.LibraryAvailable) throw new IOException("Сначала открой библиотеку в настройках.");
        if (host.Job(null)!=null) throw new IOException("Импорт уже идет.");
        SetKind(false);
        var picks=await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title=stereo ? "Выбери стереофайл" : "Импорт аудио",
            AllowMultiple=!stereo,
            FileTypeFilter=[new FilePickerFileType("Аудио и видео") { Patterns=MediaTools.Extensions.Select(e=>"*"+e).ToArray() }]
        });
        Guid? destination=folder;
        foreach (var file in picks)
        {
            if (host.Closing) break;
            if (file.TryGetLocalPath() is not { } path) { host.Alert("Выбери локальный файл."); continue; }
            await host.ImportAsync(path,destination,stereo);
        }
    }

    private void ItemMenu(Button anchor,RecorderSession s)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            void Option(string id,string label,Func<Task> action,IBrush? color=null)
                =>p.Children.Add(Ui.Option(id,label,()=>{ close(); host.Guard(action); },color:color));
            Option("item.rename","Переименовать",async ()=>
            {
                var name=await Ui.Ask(Owner,"Название записи",null,"Сохранить",s.Title);
                if (!string.IsNullOrWhiteSpace(name)) host.Edit(s.Id,t=>{t.Title=name; t.ManuallyNamed=true;});
            });
            Option("item.pin",s.Pinned?"Открепить":"Закрепить",()=>
            { host.Edit(s.Id,t=>t.Pinned=!t.Pinned); return Task.CompletedTask; });
            p.Children.Add(Ui.Tool("item.folder","Переместить в папку",button=>Ui.Menu(button,(choices,hide)=>
            {
                void Place(Guid? id)
                {
                    hide(); close();
                    host.Edit(s.Id,r=>r.FolderId=id);
                }
                choices.Children.Add(Ui.Option("item.folder.none","Без папки",()=>Place(null),s.FolderId==null));
                foreach(var f in host.Folders)
                    choices.Children.Add(Ui.Option("item.folder."+f.Id,f.Path,()=>Place(f.Id),s.FolderId==f.Id));
                choices.Children.Add(Ui.Option("item.folder.new","Новая папка…",()=>
                {
                    hide(); close(); host.Guard(async ()=>
                    {
                        var name=await Ui.Ask(Owner,"Новая папка",null,"Создать","");
                        if (string.IsNullOrWhiteSpace(name)) return;
                        var f=new RecorderFolder {Name=name};
                        host.Library.SetFolder(f);
                        host.Edit(s.Id,t=>t.FolderId=f.Id);
                    });
                },icon:Symbol.Add));
            }),Symbol.Folder));
            p.Children.Add(Rule());
            Option("item.link","Копировать ссылку на момент",()=>CopyLink(s,selected==s.Id ? Position : 0));
            Option("item.export","Экспортировать звук…",()=>ExportDialog(s,false));
            if (RecordingTranscript.HasText(s))
            {
                Option("item.copy","Копировать для ИИ",()=>CopyTranscript(s));
                Option("item.text","Сохранить TXT для ИИ…",()=>ExportTranscript(s,FileExportFormat.Txt));
            }
            Option("item.reveal","Показать в Проводнике",()=>
            { host.Reveal(host.Library.DirectoryFor(s.Id)); return Task.CompletedTask; });
            p.Children.Add(Rule());
            Option("item.delete","Переместить в корзину",async ()=>
            {
                if (await Ui.Ask(Owner,"Переместить в корзину?",s.Title+"\nВосстановить запись можно в разделе «Хранение».","Переместить")!=null)
                    host.MoveToTrash([s.Id]);
            },Palette.Error);
        },284);
    }

    private async Task CopyLink(RecorderSession recording,double time)
    {
        await Ui.CopyAsync(this,recording.Link(time));
        host.Alert(host.Automation.RegisterProtocol ? "Ссылка на запись скопирована." :
            "Ссылка скопирована. Чтобы открывать ее в Fari, включи ссылки в настройках автоматизации.");
    }
}
