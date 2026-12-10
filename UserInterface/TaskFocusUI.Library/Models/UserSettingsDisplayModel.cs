using Microsoft.VisualBasic;
using Newtonsoft.Json;
using System;
using System.ComponentModel;

namespace TaskFocusUI.Library.Models
{
    public class UserSettingsDisplayModel : INotifyPropertyChanged, ISyncableUserData
    {
        public string Id { get; set; }

        // for sync
        public ESyncableUserDataType DataType { get; } = ESyncableUserDataType.Settings;
        public DateTimeOffset ServerLastUpdated { get; set; }
        public DateTimeOffset ClientLastUpdated { get; set; }

        // user-editable properties
        // ====================
        private bool _cleanUpImmediately = false;
        public bool CleanUpImmediately
        {
            get { return _cleanUpImmediately; }
            set
            {
                ScalarChange.Set(this, ref _cleanUpImmediately, value, nameof(CleanUpImmediately), PropertyChanged);
            }
        }

        private int _cleanUpDelayDays = 7;
        public int CleanUpDelayDays
        {
            get { return _cleanUpDelayDays; }
            set
            {
                ScalarChange.Set(this, ref _cleanUpDelayDays, value, nameof(CleanUpDelayDays), PropertyChanged);
            }
        }

        private int _deleteDelayDays = 30;
        public int DeleteDelayDays
        {
            get { return _deleteDelayDays; }
            set
            {
                ScalarChange.Set(this, ref _deleteDelayDays, value, nameof(DeleteDelayDays), PropertyChanged);
            }
        }

        public UserSettingsDisplayModel Clone()
        {
            var serialized = JsonConvert.SerializeObject(this);
            var copy = JsonConvert.DeserializeObject<UserSettingsDisplayModel>(serialized)!;
            ScalarChange.CopyChanges(this, copy);
            return copy;
        }

        // for updating while maintaining references
        public void ValueAssign(UserSettingsDisplayModel source)
        {
            Id = source.Id;
            ScalarChange.Copy(this, ref _cleanUpImmediately, source.CleanUpImmediately, nameof(CleanUpImmediately), PropertyChanged);
            ScalarChange.Copy(this, ref _cleanUpDelayDays, source.CleanUpDelayDays, nameof(CleanUpDelayDays), PropertyChanged);
            ScalarChange.Copy(this, ref _deleteDelayDays, source.DeleteDelayDays, nameof(DeleteDelayDays), PropertyChanged);
            ServerLastUpdated = source.ServerLastUpdated;
            ClientLastUpdated = source.ClientLastUpdated;
            ScalarChange.CopyChanges(source, this);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public void CallPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
