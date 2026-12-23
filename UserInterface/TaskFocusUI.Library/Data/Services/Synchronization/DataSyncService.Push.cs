using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services.Synchronization
{
    // the order things are sent in, and what new rows share
    public partial class DataSyncService
    {
        private async Task<DataSyncResult> PushSync(ClientSession session)
        {
            session.PushPass++;
            DataSyncResult result = new();
            if (_dataState.GetChangedUserData() is UserDisplayModel user)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, user));
            session.Check();
            if (_dataState.GetChangedSettingsData() is UserSettingsDisplayModel settings)
                result = _dataHelper.CombineSyncResults(result, await PushSyncableUserData(session, settings));
            session.Check();

            var contexts = _dataState.GetChangedContextData();
            // tasks need the IDs of new parents to store their links
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, contexts, row => row.Clone(), creates: true));
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedProjectData(), row => row.Clone(), creates: true));
            HttpRequestException? skipped = null;
            result = _dataHelper.CombineSyncResults(result, await PushTasks(session, skipCreate: error =>
                skipped = skipped is { StatusCode: not HttpStatusCode.BadRequest } ? skipped : error));
            session.Check();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, _dataState.GetChangedProjectData(), row => row.Clone()));
            session.Check();
            result = _dataHelper.CombineSyncResults(result, await PushRows(session, contexts, row => row.Clone()));
            lock (session.Gate)
            {
                session.Check();
                if (contexts.Count == 0) _dataState.SetTempContextId(0);
            }
            // pulling now could show a stored task beside its unconfirmed draft
            if (skipped != null) throw skipped;
            if (SaveImmediately && (_dataHelper.SyncChangesDetected(result) || !HasPendingChanges(session))) session.RetryStep = 0;
            return result;
        }

        private async Task<DataSyncResult> PushRows<T>(ClientSession session, List<T> queue, Func<T, T> clone, bool creates = false)
            where T : class, ISyncableData
        {
            DataSyncResult result = new();
            T[] entries;
            lock (session.Gate) entries = queue.ToArray();
            foreach (var queued in entries)
                result = _dataHelper.CombineSyncResults(result, await PushRow(session, queue, queued, clone, creates));
            return result;
        }

        private async Task<DataSyncResult> PushRow<T>(ClientSession session, List<T> queue, T queued, Func<T, T> clone, bool creates)
            where T : class, ISyncableData
        {
            Guid? retryKey = null;
            while (true)
            {
                T sent;
                ClientSession.CreateAttempt? replay;
                object? create = null;
                ClientWrite? write = null;
                lock (session.Gate)
                {
                    session.Check();
                    if (!queue.Contains(queued)) return default;
                    replay = session.Creates.GetValueOrDefault(queued);
                    bool needsCreate = queued.Id == null && (!queued.Deleted.HasValue || replay != null);
                    if (creates != needsCreate || queued.Id.HasValue && queued.Deleted.HasValue && HasPendingTaskWrites(session))
                        return default;
                    // the reply can confirm only the body and snapshot from the earlier send
                    sent = replay?.Sent is T original ? original : clone(queued);
                    if (replay != null)
                        (create, write) = (replay.Body, replay.Write);
                    else if (needsCreate)
                    {
                        if (sent.ServerLastUpdated == DateTimeOffset.MinValue)
                            sent.ServerLastUpdated = DateTimeOffset.Now;
                        create = sent switch
                        {
                            ProjectDisplayModel project => _mapper.Map<ProjectModel>(project),
                            ContextDisplayModel context => _mapper.Map<ContextModel>(context),
                            _ => throw new InvalidOperationException()
                        };
                        write = session.Snapshot(queued, create, sent.ClientLastUpdated, sent.Deleted);
                        session.Creates[queued] = new(retryKey ?? Guid.NewGuid(), create, write, sent);
                    }
                }

                using var saving = new SaveWrite(_dataState, session);
                DataSyncResult pushed;
                long? revision;
                try { (pushed, revision) = await PushSyncableData(session, sent, queued, create, write, saving); }
                catch (HttpRequestException ex) when (retryKey == null && replay != null && ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    if (queued.Deleted.HasValue) return default;
                    retryKey = replay.Key;
                    continue;
                }
                lock (session.Gate)
                {
                    session.Check();
                    if (sent.Id.HasValue && sent.Deleted.HasValue && pushed.NumRowsDeleted == 0) return pushed;
                    if (IsSameRevision(queued, sent) && (revision == null || session.RevisionOf(queued) == revision))
                        queue.Remove(queued);
                    else
                        queued.ServerLastUpdated = sent.ServerLastUpdated;
                }
                return pushed;
            }
        }

        private bool HasPendingTaskWrites(ClientSession session)
        {
            lock (session.Gate) return _dataState.GetChangedTaskData().Exists(task => task.Id.HasValue);
        }

        private static bool IsSameRevision(ISyncableData queued, ISyncableData sent) =>
            queued.ClientLastUpdated == sent.ClientLastUpdated && queued.Deleted == sent.Deleted;

        private static bool IsSameRevision(ClientSession session, ISyncableData queued, ClientWrite write) =>
            session.RevisionOf(queued) == write.Revision && queued.ClientLastUpdated == write.MadeAt &&
            queued.Deleted == write.Deleted;

        private static async Task<T> ObserveCreateReply<T>(
            ClientSession session, ISyncableData queued, Task<T> request, Func<T, int?> id)
        {
            try
            {
                var reply = await request;
                if (reply is null || id(reply) is not > 0)
                    throw new HttpRequestException("Create reply did not contain an ID.", null, HttpStatusCode.OK);
                return reply;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                lock (session.Gate) session.Creates.Remove(queued);
                throw;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or UnsupportedMediaTypeException)
            {
                throw new HttpRequestException("Could not read the create reply.", ex, HttpStatusCode.OK);
            }
        }
    }
}
