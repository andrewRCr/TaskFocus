using System;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        // helper methods
        // ====================

        // updates local "working" copy of settings data, for use after sync
        private void UpdateWorkingSettingsFromDataState()
        {
            UserSettingsDisplayModel workingUserSettings = _dataState.GetUserSettings()!.Clone();
            _dataState.SetWorkingUserSettings(workingUserSettings);
        }

        // data state CRUD operations
        // ====================

        // for front-end access to data state
        public UserSettingsDisplayModel? GetDataStateUserSettings() => _dataState.GetWorkingUserSettings();

        // for populating local data state
        public async Task FetchRemoteSettingsData()
        {
            var session = _dataState.GetSession();
            var userSettings = await _userEndpoint.GetCurrentUserSettings();
            session.Check();
            var displayUserSettings = _mapper.Map<UserSettingsDisplayModel>(userSettings);

            _dataState.SetUserSettings(displayUserSettings); 
            UpdateWorkingSettingsFromDataState(); // will trigger UI update
        }

        // validates request, performs additional processing, flags for sync, refreshes UI
        public void UpdateSettingsData(UserSettingsDisplayModel workingSettings)
        {
            var session = Session;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                // an invalid delay keeps its saved value so the other settings can still be updated
                var settings = workingSettings.Clone();
                var current = _dataState.GetUserSettings()!;
                if (settings.CleanUpDelayDays is < 1 or > 90)
                {
                    settings.CleanUpDelayDays = current.CleanUpDelayDays;
                    ScalarChange.CopyChange(current, settings, nameof(settings.CleanUpDelayDays));
                }
                if (settings.DeleteDelayDays is < 1 or > 90)
                {
                    settings.DeleteDelayDays = current.DeleteDelayDays;
                    ScalarChange.CopyChange(current, settings, nameof(settings.DeleteDelayDays));
                }
                if (!_dataHelper.HasSettingsDataChanged(settings))
                {
                    // a re-entered delay can replace the mutation carried by a write already queued for the same value
                    var queuedSettings = _dataState.GetChangedSettingsData();
                    CarryDelay(nameof(settings.CleanUpDelayDays), settings.CleanUpDelayDays, queuedSettings?.CleanUpDelayDays);
                    CarryDelay(nameof(settings.DeleteDelayDays), settings.DeleteDelayDays, queuedSettings?.DeleteDelayDays);
                    return;

                    void CarryDelay(string field, int value, int? queuedValue)
                    {
                        ScalarChange.CopyNewerChange(settings, current, field);
                        if (queuedSettings != null && queuedValue == value)
                            ScalarChange.CopyNewerChange(settings, queuedSettings, field);
                    }
                }

                settings.ClientLastUpdated = workingSettings.ClientLastUpdated = DateTimeOffset.Now;
                current.ValueAssign(settings);

                var queued = _dataState.GetChangedSettingsData();
                if (queued == null) _dataState.SetChangedSettingsData(queued = settings.Clone());
                else queued.ValueAssign(settings);
                session.Restamp(queued);
            }
            _dataState.PublishSave(session);
        }
    }
}
