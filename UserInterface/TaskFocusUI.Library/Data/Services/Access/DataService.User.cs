using System;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        // helper methods
        // ====================

        // updates local "working" copy of current user data, for use after sync
        private void UpdateWorkingCurrentUserFromDataState()
        {
            UserDisplayModel workingCurrentUser = _dataState.GetCurrentUser()!.Clone();
            _dataState.SetWorkingCurrentUser(workingCurrentUser);
        }

        // wrappers, so front-end only deals with the data service
        public async Task<bool> CheckUserExists(UserModel user) => await _userEndpoint.CheckUserExists(user);
        public async Task<bool> CheckPasswordValid(CheckPasswordModel checkPasswordModel) => await _userEndpoint.CheckPasswordValid(checkPasswordModel);
        public async Task<bool> CheckUserEmailConfirmed(UserModel userModel) => await _userEndpoint.CheckUserEmailConfirmed(userModel);
        public async Task ConfirmEmail(ConfirmEmailModel confirmEmailModel) => await _userEndpoint.ConfirmEmail(confirmEmailModel);
        public async Task ConfirmUpdatedEmail(ConfirmUpdatedEmailModel confirmUpdatedEmailModel) => await _userEndpoint.ConfirmUpdatedEmail(confirmUpdatedEmailModel);
        public async Task SendEmailConfirmationLink(UserModel userModel) => await _userEndpoint.SendEmailConfirmationLink(userModel);
        public async Task SendPasswordResetEmail(UserModel userModel) => await _userEndpoint.SendPasswordResetEmail(userModel);
        public async Task SendPasswordChangeSuccessEmail(UserModel user) => await _userEndpoint.SendPasswordChangeSuccessEmail(user);

        // data state CRUD operations
        // ====================

        // for front-end access to data state
        public UserDisplayModel? GetDataStateCurrentUser() => _dataState.GetWorkingCurrentUser();

        // for bypassing display mapping
        public async Task<UserModel> GetRawCurrentUserData() => await _userEndpoint.GetCurrentUserData();

        // for populating local data state
        public async Task FetchRemoteUserData()
        {
            var session = Session;
            var userData = await _userEndpoint.GetCurrentUserData();
            session.Check();
            var displayUserData = _mapper.Map<UserDisplayModel>(userData);
            _dataState.SetCurrentUser(displayUserData); 
            UpdateWorkingCurrentUserFromDataState(); // will trigger UI update
        }

        public async Task CreateUser(CreateUserModel userModel) => await _userEndpoint.CreateUser(userModel);

        // update local data state: user name data (only)
        // validates request, performs additional processing, flags for sync, refreshes UI
        public void UpdateUserNameData(UserDisplayModel workingCurrentUser)
        {
            var session = Session;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving || !_dataState.IsDataLoaded() ||
                    !_dataHelper.HasUserDataChanged(workingCurrentUser)) return;

                workingCurrentUser.ClientLastUpdated = DateTimeOffset.Now;
                _dataState.GetCurrentUser()!.ValueAssign(workingCurrentUser);

                var queued = _dataState.GetChangedUserData();
                if (queued == null) _dataState.SetChangedUserData(queued = workingCurrentUser.Clone());
                else queued.ValueAssign(workingCurrentUser);
                session.Restamp(queued);
            }
            _dataState.PublishSave(session);
        }

        public async Task<bool> RequestUpdateEmail(UserModel user)
        {
            var session = Session;
            if (!CanEdit || Interlocked.CompareExchange(ref session.AccountRequest, 1, 0) != 0) return false;

            try
            {
                bool result = await _userEndpoint.RequestUpdateEmail(user);
                if (session.Token.IsCancellationRequested) return false;
                InvokeSyncRequest(nameof(RequestUpdateEmail));
                return result;
            }
            finally
            {
                Interlocked.Exchange(ref session.AccountRequest, 0);
            }
        }

        public async Task UpdatePassword(CreateUserModel updatedUserModel)
        {
            var session = Session;
            if (!CanEdit || Interlocked.CompareExchange(ref session.AccountRequest, 1, 0) != 0)
            {
                throw new InvalidOperationException("An account update is already in progress. Please try again.");
            }

            try
            {
                await _userEndpoint.UpdatePassword(updatedUserModel);
            }
            finally
            {
                Interlocked.Exchange(ref session.AccountRequest, 0);
            }
        }

        public async Task ResetPassword(ResetPasswordModel resetPasswordModel) => await _userEndpoint.ResetPassword(resetPasswordModel);




    }
}
