using System;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // the name and settings, both ways: whole rows, and the later change wins
    public partial class DataSyncService
    {
        private async Task<DataSyncResult> PushSyncableUserData(ClientSession session, ISyncableUserData userData)
        {
            DataSyncResult result = new();
            using var saving = new SaveWrite(_dataState, session);
            ISyncableUserData serverData = userData.DataType == ESyncableUserDataType.User ?
                await _userEndpoint.GetCurrentUserData() : await _userEndpoint.GetCurrentUserSettings();

            EDataRefreshType? refresh = null;
            bool loses;
            lock (session.Gate)
            {
                session.Check();
                loses = QueuedChangeLoses(serverData, userData);
                if (loses)
                {
                    if (userData.Id is { } id) session.Discard(userData, id);
                    Dequeue(userData);
                    // the page takes the newer row now: a save fetches nothing afterwards, and the next change here would send the dropped values again
                    if (serverData is UserModel ? ShowUser(_mapper.Map<UserDisplayModel>(serverData), notify: false)
                                                : ShowSettings(_mapper.Map<UserSettingsDisplayModel>(serverData), notify: false))
                        refresh = serverData is UserModel ? EDataRefreshType.User : EDataRefreshType.Settings;
                }
            }
            if (loses)
            {
                Announce(session, refresh);
                return result;
            }

            DateTimeOffset savedAt;
            object body;
            ClientWrite write;
            lock (session.Gate)
            {
                session.Check();
                savedAt = DateTimeOffset.Now;
                if (userData is UserDisplayModel user)
                {
                    var name = _mapper.Map<UserModel>(user);
                    name.ServerLastUpdated = savedAt;
                    body = name;
                }
                else
                {
                    var settings = _mapper.Map<UserSettingsModel>((UserSettingsDisplayModel)userData);
                    settings.ServerLastUpdated = savedAt;
                    body = settings;
                }
                write = session.Snapshot(userData, body, userData.ClientLastUpdated, null);
            }

            saving.Start();
            if (body is UserModel sentUser) await _userEndpoint.UpdateName(sentUser);
            else await _userEndpoint.UpdateUserSettings((UserSettingsModel)body);

            lock (session.Gate)
            {
                session.Check();
                session.Acknowledge(write);
                bool current = session.RevisionOf(userData) == write.Revision && userData.ClientLastUpdated == write.MadeAt;
                if (body is UserModel sentName)
                {
                    var saved = _dataState.GetCurrentUser()!;
                    if (current)
                    {
                        saved = saved.Clone();
                        (saved.FirstName, saved.LastName) = (sentName.FirstName, sentName.LastName);
                        (saved.ClientLastUpdated, saved.ServerLastUpdated) = (sentName.ClientLastUpdated, savedAt);
                        if (ShowUser(saved, notify: false)) refresh = EDataRefreshType.User;
                    }
                    else
                    {
                        saved.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingCurrentUser() is { } working) working.ServerLastUpdated = savedAt;
                    }
                    session.PushedUser = true;
                }
                else
                {
                    if (current)
                    {
                        var saved = _mapper.Map<UserSettingsDisplayModel>((UserSettingsModel)body);
                        if (ShowSettings(saved, notify: false)) refresh = EDataRefreshType.Settings;
                    }
                    else
                    {
                        _dataState.GetUserSettings()!.ServerLastUpdated = savedAt;
                        if (_dataState.GetWorkingUserSettings() is { } working) working.ServerLastUpdated = savedAt;
                    }
                    session.PushedSettings = true;
                }

                userData.ServerLastUpdated = savedAt;
                if (current) Dequeue(userData);
                result.NumRowsUpdated++;
            }

            Announce(session, refresh);
            return result;
        }

        // outside the lock, as the pages answer at once
        private void Announce(ClientSession session, EDataRefreshType? refresh)
        {
            if (refresh.HasValue && !session.Token.IsCancellationRequested)
                _dataState.InvokeDataStateChanged(refresh.Value.ToString());
        }

        private void Dequeue(ISyncableUserData queued)
        {
            if (queued.DataType == ESyncableUserDataType.User) _dataState.SetChangedUserData(null);
            else _dataState.SetChangedSettingsData(null);
        }

        // a queued name or settings change loses only to a change saved elsewhere since this device last loaded or saved
        // the row, and then only if that change was made later. the first test needs no clock, so a device whose clock
        // differs from the server's still saves an edit made against the row it holds.
        private static bool QueuedChangeLoses(ISyncableUserData serverRow, ISyncableUserData queued) =>
            serverRow.ServerLastUpdated != queued.ServerLastUpdated && serverRow.ClientLastUpdated > queued.ClientLastUpdated;

        private bool ShowUser(UserDisplayModel user, bool notify = true)
        {
            _dataState.SetCurrentUser(user);
            if (_dataState.GetWorkingCurrentUser() is not UserDisplayModel workingUser) return false;
            if (_dataHelper.HasUserDataChanged(workingUser) || workingUser.Email != user.Email)
            {
                _dataState.SetWorkingCurrentUser(user.Clone(), notify);
                return true;
            }
            (workingUser.ServerLastUpdated, workingUser.ClientLastUpdated) = (user.ServerLastUpdated, user.ClientLastUpdated);
            return false;
        }

        // as ShowUser, for settings; cleanup reads these, so it follows the saved delays
        private bool ShowSettings(UserSettingsDisplayModel settings, bool notify = true)
        {
            _dataState.SetUserSettings(settings);
            if (_dataState.GetWorkingUserSettings() is not UserSettingsDisplayModel workingSettings) return false;
            if (_dataHelper.HasSettingsDataChanged(workingSettings))
            {
                _dataState.SetWorkingUserSettings(settings.Clone(), notify);
                return true;
            }
            (workingSettings.ServerLastUpdated, workingSettings.ClientLastUpdated) = (settings.ServerLastUpdated, settings.ClientLastUpdated);
            return false;
        }

        // process local user data updates based on remote data row 
        private async Task<DataSyncResult> PullSyncableUserData(ClientSession session, ISyncableUserData userData)
        {
            DataSyncResult result = new();

            ISyncableUserData serverData = userData.DataType == ESyncableUserDataType.User ?
                await _userEndpoint.GetCurrentUserData() : await _userEndpoint.GetCurrentUserSettings();
                session.Check();

            // only pull if we didn't just push the change
            if (userData.DataType == ESyncableUserDataType.User && !session.PushedUser && _dataState.GetChangedUserData() == null ||
                userData.DataType == ESyncableUserDataType.Settings && !session.PushedSettings && _dataState.GetChangedSettingsData() == null)
            {
                // update local data store (with the row's own timestamps, which the next push compares)
                switch (userData.DataType)
                {
                    case ESyncableUserDataType.User:

                        UserModel serverUser = (UserModel)userData;
                        var displayServerUser = _mapper.Map<UserDisplayModel>(serverUser);
                        ShowUser(displayServerUser);

                        break;

                    case ESyncableUserDataType.Settings:

                        UserSettingsModel serverSettings = (UserSettingsModel)serverData;
                        var displayServerSettings = _mapper.Map<UserSettingsDisplayModel>(serverData);
                        ShowSettings(displayServerSettings);

                        break;

                    default:
                        break;
                }

                result.NumRowsUpdated++;
            }

            return result;
        }
    }
}
