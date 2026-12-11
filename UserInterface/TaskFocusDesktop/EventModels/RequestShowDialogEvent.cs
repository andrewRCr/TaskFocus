using System;
using TaskFocusDesktop.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.EventModels
{
    public class RequestShowDialogEvent
    {
        public ViewCatalog.DialogView RequestedDialogView { get; set; }
        internal CollectionDialogTarget? CollectionTarget { get; }

        public RequestShowDialogEvent(ViewCatalog.DialogView requestedDialogView) : this(requestedDialogView, null) { }

        internal RequestShowDialogEvent(ViewCatalog.DialogView requestedDialogView, CollectionDialogTarget? collectionTarget)
        {
            RequestedDialogView = requestedDialogView;
            CollectionTarget = collectionTarget;
        }
    }

    internal sealed record CollectionDialogTarget(string Name, Func<ICollectionDisplayModel?> Resolve);
}
