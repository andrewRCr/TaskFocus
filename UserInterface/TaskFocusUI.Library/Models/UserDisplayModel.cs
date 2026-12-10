using Newtonsoft.Json;
using System;
using System.ComponentModel;

namespace TaskFocusUI.Library.Models
{
    public class UserDisplayModel : INotifyPropertyChanged, ISyncableUserData
    {
        public string Id { get; set; }
        public string Email { get; set; }

        // for sync
        public ESyncableUserDataType DataType { get; } = ESyncableUserDataType.User;
        public DateTimeOffset ServerLastUpdated { get; set; }
        public DateTimeOffset ClientLastUpdated { get; set; }

        // user-editable properties
        // ====================
        private string? _firstName;
        public string? FirstName
        {
            get { return _firstName; }
            set
            {
                ScalarChange.Set(this, ref _firstName, value, nameof(FirstName), PropertyChanged);
            }
        }

        private string? _lastName;
        public string? LastName
        {
            get { return _lastName; }
            set
            {
                ScalarChange.Set(this, ref _lastName, value, nameof(LastName), PropertyChanged);
            }
        }

        public UserDisplayModel Clone()
        {
            var serialized = JsonConvert.SerializeObject(this);
            var copy = JsonConvert.DeserializeObject<UserDisplayModel>(serialized)!;
            ScalarChange.CopyChanges(this, copy);
            return copy;
        }

        // for updating while maintaining references
        public void ValueAssign(UserDisplayModel source)
        {
            Id = source.Id;
            Email = source.Email;
            ScalarChange.Copy(this, ref _firstName, source.FirstName, nameof(FirstName), PropertyChanged);
            ScalarChange.Copy(this, ref _lastName, source.LastName, nameof(LastName), PropertyChanged);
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
