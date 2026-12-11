namespace TaskFocusUI.Library.Models
{
    public interface ICollectionDisplayModel : ISyncableData
    {
        string Name { get; }
        int? OrderIndex { get; set; }
    }
}
