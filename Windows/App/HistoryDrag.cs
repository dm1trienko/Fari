using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    // A drag is local to this library. Nothing is placed on the Windows
    // clipboard and an external file or link can never move a recording.
    private readonly Dictionary<Button,(Group Kind, Guid? Folder)> destinations=[];
    private (Button Source,Guid Id,Point Origin,IPointer Pointer)? drag;
    private Button? hover;
    private IBrush? previousBackground;
    private bool moving;

    private void EnableDrag(Button button,Guid id)
    {
        button.AddHandler(PointerPressedEvent,(_,e)=>
        {
            if (!showFolders || e.Pointer.Type!=PointerType.Mouse || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            CancelDrag();
            drag=(button,id,e.GetPosition(this),e.Pointer);
        },RoutingStrategies.Tunnel,true);
        button.AddHandler(PointerMovedEvent,(_,e)=>
        {
            if (drag is not { } current || current.Source!=button || current.Pointer!=e.Pointer) return;
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) { CancelDrag(); return; }
            var point=e.GetPosition(this);
            if (!moving && Math.Abs(point.X-current.Origin.X)+Math.Abs(point.Y-current.Origin.Y)<7) return;
            moving=true;
            button.Opacity=.56;
            var target=DropAt(point);
            if (target==hover) return;
            RestoreDropHighlight();
            if (target==null) return;
            hover=target;
            previousBackground=hover.Background;
            hover.Background=Palette.Selection;
        },RoutingStrategies.Tunnel,true);
        button.AddHandler(PointerReleasedEvent,(_,e)=>
        {
            if (drag is not { } current || current.Source!=button || current.Pointer!=e.Pointer) return;
            var target=moving ? DropAt(e.GetPosition(this)) : null;
            CancelDrag();
            if (target==null || !destinations.TryGetValue(target,out var destination)) return;
            // Let the button release its own pointer capture before rebuilding rows.
            var owner=host.Library;
            Dispatcher.UIThread.Post(()=>
            {
                if (host.Closing || !attached || transcriptMode || owner!=host.Library) return;
                try { Flush(); } catch(Exception error) { host.Alert(error.Message); return; }
                if (destination.Kind==Group.Pinned) host.Edit(current.Id,s=>s.Pinned=true);
                else host.Edit(current.Id,s=>s.FolderId=destination.Folder);
            });
        },RoutingStrategies.Tunnel,true);
        button.PointerCaptureLost+=(_,_)=>{ if (drag?.Source==button) CancelDrag(); };
    }

    private Button? DropAt(Point point)
    {
        if (!folderHost.IsVisible || folderHost.TranslatePoint(default,this) is not { } left ||
            !new Rect(left,folderHost.Bounds.Size).Contains(point)) return null;
        return destinations.Keys.FirstOrDefault(b=>b.IsEffectivelyVisible && b.IsEffectivelyEnabled &&
            b.TranslatePoint(default,this) is { } p && new Rect(p,b.Bounds.Size).Contains(point));
    }

    private void RestoreDropHighlight()
    {
        if (hover==null) return;
        hover.Background=previousBackground;
        hover=null;
        previousBackground=null;
    }
    private void CancelDrag()
    {
        if (drag is { } current) current.Source.Opacity=1;
        RestoreDropHighlight();
        drag=null;
        moving=false;
    }
}
