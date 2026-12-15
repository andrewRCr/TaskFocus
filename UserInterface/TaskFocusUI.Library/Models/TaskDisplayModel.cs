using Newtonsoft.Json;
using System;
using System.ComponentModel;
using System.Reflection;

namespace TaskFocusUI.Library.Models
{
    public class TaskDisplayModel : INotifyPropertyChanged, ISyncableData
    {
        public int? Id { get; set; }
        public string UserId { get; set; }
        public DateTime? DateCompleted { get; set; }
        public int? ProjectId { get; set; }
        public int? ContextId { get; set; }

        // for sync
        public ESyncableDataType DataType { get; } = ESyncableDataType.Task;
        public DateTimeOffset ServerLastUpdated { get; set; }
        public DateTimeOffset ClientLastUpdated { get; set; }
        public DateTimeOffset? Deleted { get; set; }
        // for local tracking of new adds pre-push
        public int? TempLocalId { get; set; }

        // directly editable (by user or app) properties
        // ====================
        private string? _taskName;
        public string? TaskName
        {
            get { return _taskName; }
            set
            {
                ScalarChange.Set(this, ref _taskName, value, nameof(TaskName), PropertyChanged);
            }
        }

        private bool _completed = false;
        public bool Completed
        {
            get { return _completed; }
            set
            {
                ScalarChange.Set(this, ref _completed, value, nameof(Completed), PropertyChanged);
            }
        }

        private bool _cleanedUp = false;
        public bool CleanedUp
        {
            get { return _cleanedUp; }
            set
            {
                ScalarChange.Set(this, ref _cleanedUp, value, nameof(CleanedUp), PropertyChanged);
            }
        }

        private bool _starred = false;
        public bool Starred
        {
            get { return _starred; }
            set
            {
                ScalarChange.Set(this, ref _starred, value, nameof(Starred), PropertyChanged);
            }
        }

        private string? _projectName;
        public string? ProjectName
        {
            get { return _projectName; }
            set
            {
                ScalarChange.Set(this, ref _projectName, value, nameof(ProjectName), PropertyChanged);
            }
        }

        private string? _contextName;
        public string? ContextName
        {
            get { return _contextName; }
            set
            {
                ScalarChange.Set(this, ref _contextName, value, nameof(ContextName), PropertyChanged);
            }
        }

        private DateTime? _dueDate;
        public DateTime? DueDate
        {
            get { return _dueDate; }
            set
            {
                ScalarChange.Set(this, ref _dueDate, value, nameof(DueDate), PropertyChanged);
            }
        }

        private int? _inboxIndex;
        public int? InboxIndex
        {
            get { return _inboxIndex; }
            set
            {
                ScalarChange.Set(this, ref _inboxIndex, value, nameof(InboxIndex), PropertyChanged);
            }
        }

        private int? _projectIndex;
        public int? ProjectIndex
        {
            get { return _projectIndex; }
            set
            {
                ScalarChange.Set(this, ref _projectIndex, value, nameof(ProjectIndex), PropertyChanged);
            }
        }

        private int? _contextIndex;
        public int? ContextIndex
        {
            get { return _contextIndex; }
            set
            {
                ScalarChange.Set(this, ref _contextIndex, value, nameof(ContextIndex), PropertyChanged);
            }
        }

        private int? _todayIndex;
        public int? TodayIndex
        {
            get { return _todayIndex; }
            set
            {
                ScalarChange.Set(this, ref _todayIndex, value, nameof(TodayIndex), PropertyChanged);
            }
        }

        // helper properties / methods
        // ====================

        // indexer
        public object this[string propertyName]
        {
            get
            {
                var properties = typeof(TaskDisplayModel)
                        .GetProperties(BindingFlags.Public | BindingFlags.Instance);

                foreach (var property in properties)
                {
                    if (property.Name == propertyName && property.CanRead)
                        return property.GetValue(this, null)!;
                }

                throw new ArgumentException($"Can't find property {propertyName}!");

            }
            set
            {
                Type thisType = typeof(TaskDisplayModel);
                PropertyInfo? thisPropInfo = thisType.GetProperty(propertyName);
                if (thisPropInfo != null) thisPropInfo.SetValue(this, value, null);
            }
        }

        // for deep copies
        public TaskDisplayModel Clone()
        {
            var serialized = JsonConvert.SerializeObject(this);
            var copy = JsonConvert.DeserializeObject<TaskDisplayModel>(serialized)!;
            ScalarChange.CopyChanges(this, copy);
            return copy;
        }

        // for updating while maintaining references
        internal void Relabel(bool project, string name)
        {
            if (project) ScalarChange.Copy(this, ref _projectName, name, nameof(ProjectName), PropertyChanged);
            else ScalarChange.Copy(this, ref _contextName, name, nameof(ContextName), PropertyChanged);
        }

        public void ValueAssign(TaskDisplayModel source)
        {
            Id = source.Id;
            UserId = source.UserId;
            ScalarChange.Copy(this, ref _taskName, source.TaskName, nameof(TaskName), PropertyChanged);
            ProjectId = source.ProjectId;
            ScalarChange.Copy(this, ref _projectName, source.ProjectName, nameof(ProjectName), PropertyChanged);
            ContextId = source.ContextId;
            ScalarChange.Copy(this, ref _contextName, source.ContextName, nameof(ContextName), PropertyChanged);
            ScalarChange.Copy(this, ref _dueDate, source.DueDate, nameof(DueDate), PropertyChanged);
            ScalarChange.Copy(this, ref _starred, source.Starred, nameof(Starred), PropertyChanged);
            ScalarChange.Copy(this, ref _completed, source.Completed, nameof(Completed), PropertyChanged);
            DateCompleted = source.DateCompleted;
            ScalarChange.Copy(this, ref _cleanedUp, source.CleanedUp, nameof(CleanedUp), PropertyChanged);
            ScalarChange.Copy(this, ref _inboxIndex, source.InboxIndex, nameof(InboxIndex), PropertyChanged);
            ScalarChange.Copy(this, ref _todayIndex, source.TodayIndex, nameof(TodayIndex), PropertyChanged);
            ScalarChange.Copy(this, ref _projectIndex, source.ProjectIndex, nameof(ProjectIndex), PropertyChanged);
            ScalarChange.Copy(this, ref _contextIndex, source.ContextIndex, nameof(ContextIndex), PropertyChanged);
            ServerLastUpdated = source.ServerLastUpdated;
            ClientLastUpdated = source.ClientLastUpdated;
            Deleted = source.Deleted;
            TempLocalId = source.TempLocalId;
            ScalarChange.CopyChanges(source, this);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public void CallPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
