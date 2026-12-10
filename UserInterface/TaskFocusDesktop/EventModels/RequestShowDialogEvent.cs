using TaskFocusDesktop.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.EventModels
{
    public class RequestShowDialogEvent
    {
        public ViewCatalog.DialogView RequestedDialogView { get; set; }
        public ISyncableData? CollectionTarget { get; }

        public RequestShowDialogEvent(ViewCatalog.DialogView requestedDialogView, ISyncableData? collectionTarget = null)
        {
            RequestedDialogView = requestedDialogView;
            CollectionTarget = collectionTarget;
        }
    }
}
