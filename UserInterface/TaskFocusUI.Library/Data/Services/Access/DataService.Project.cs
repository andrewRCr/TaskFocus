using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Data.Services
{
    public partial class DataService
    {
        private List<TaskDisplayModel> ProjectTasks(int? id, string name) =>
            _dataState.GetWorkingTasks()!.Where(task => IsAssignedToCollection(task.ProjectId, task.ProjectName, id, name)).ToList();

        // updates local "working" copy of project data, for use after sync
        private void UpdateWorkingProjectsFromDataState()
        {
            List<ProjectDisplayModel> workingProjectList = _dataState.GetProjects()!.ConvertAll(project => project.Clone());
            _dataState.SetWorkingProjects(workingProjectList);
        }

        // ensure one update call at a time
        // data state CRUD operations
        // ====================

        // for front-end access to data state
        public List<ProjectDisplayModel>? GetDataStateProjects() => _dataState.GetWorkingProjects();

        // for populating local data state
        public async Task FetchRemoteProjectData()
        {
            var session = _dataState.GetSession();
            var projectList = await _projectEndpoint.GetAllProjectsForUser();
            session.Check();
            projectList.Sort((a, b) => Nullable.Compare(a.OrderIndex, b.OrderIndex));

            var displayProjectList = _mapper.Map<List<ProjectDisplayModel>>(projectList);
            lock (session.Gate)
                ReplaceCollections(session, displayProjectList, _dataState.GetChangedProjectData(), row => row.Clone(), rows => _dataState.SetProjects(rows));
            UpdateWorkingProjectsFromDataState();

            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
        }

        public async Task FetchRemoteProjectAndTasksById(int id)
        {
            var session = _dataState.GetSession();
            var project = await _projectEndpoint.GetProjectById(id);
            session.Check();
            var displayProject = _mapper.Map<ProjectDisplayModel>(project);
            _dataHelper.FocusedProject = displayProject;

            var projectTasks = await _taskEndpoint.GetAllProjectTasksById(id);
            session.Check();
            var displayProjectTasks = _mapper.Map<List<TaskDisplayModel>>(projectTasks);
            _dataHelper.FocusedProjectTasks = displayProjectTasks;
        }

        // validates request, processes local add, flags for sync, refreshes UI
        public ProjectDisplayModel? AddProject(ProjectModel newProject)
        {
            var session = Session;
            if (session.Leaving) return null;
            if (CollectionNames.IsInvalid(newProject.ProjectName, true)) { return null; }

            if (!_dataHelper.IsNewProjectNameUnique(newProject.ProjectName))
            {
                LogError("Unable to create project: project names must be unique.");
                return null;
            }

            newProject.ProjectName = CollectionNames.ForCreate(newProject.ProjectName, true);
            // map to display model
            ProjectDisplayModel newDisplayProject = _mapper.Map<ProjectDisplayModel>(newProject);
            // determine OrderIndex for project
            newDisplayProject.OrderIndex = _dataState.GetProjects()!.Max(x => x.OrderIndex) + 1 ?? 0;
            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return null;
                // give temp local tracking id
                var currentTempId = _dataState.GetTempProjectId();
                newDisplayProject.TempLocalId = _dataState.SetTempProjectId(++currentTempId);

                // flag for sync
                newDisplayProject.ClientLastUpdated = DateTimeOffset.Now;
                var queued = newDisplayProject.Clone();
                _dataState.GetChangedProjectData().Add(queued);
                session.Restamp(queued);

                // update local data state
                _dataState.GetWorkingProjects()!.Add(newDisplayProject.Clone());
                _dataState.GetProjects()!.Add(newDisplayProject.Clone());
            }

            _dataState.PublishSave(session);
            // trigger UI update + request sync
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
            InvokeSyncRequest(nameof(AddProject));                           

            return newDisplayProject;
        }

        // validates request, processes local delete, flags for sync, refreshes UI
        public void DeleteProject(ProjectDisplayModel workingProject)
        {
            var session = Session;
            if (session.Leaving) return;
            // map from ProjectDisplayModel to ProjectModel
            ProjectModel project = _mapper.Map<ProjectModel>(workingProject);

            foreach (var task in ProjectTasks(project.Id, project.ProjectName))
            {
                task.ProjectName = null;
                UpdateTaskData(task);
            }

            lock (session.Gate)
            {
                if (session != Session || session.Leaving) return;
                EndRow(session, workingProject);
                // update local data state
                if (project.Id == null) // never existed on server; insert was pending push
                {
                    // local delete
                    var dataStateProject = _dataState.GetProjects()!.Find(x => x.TempLocalId == workingProject.TempLocalId);
                    if (dataStateProject != null) _dataState.GetProjects()!.Remove(dataStateProject);
                    var changedProject = _dataState.GetChangedProjectData().Find(x => x.TempLocalId == workingProject.TempLocalId);
                    if (changedProject != null)
                    {
                        if (session.Creates.ContainsKey(changedProject))
                        {
                            changedProject.Deleted = DateTimeOffset.Now;
                            changedProject.ClientLastUpdated = changedProject.Deleted.Value;
                            session.Restamp(changedProject);
                        }
                        else
                        {
                            _dataState.GetChangedProjectData().Remove(changedProject);
                            session.WriteRevision++;
                        }
                    }
                    _dataState.GetWorkingProjects()!.Remove(workingProject);
                }
                else
                {
                    ProjectDisplayModel dataStateProject = _dataState.GetProjects()!.Find(x => x.Id == project.Id)!;
                    // flag for server delete on sync
                    dataStateProject.Deleted = DateTimeOffset.Now;
                    dataStateProject.ClientLastUpdated = DateTimeOffset.Now;

                    var queuedProject = _dataState.GetChangedProjectData().Find(x => x.Id == dataStateProject.Id);
                    if (queuedProject == null) _dataState.GetChangedProjectData().Add(queuedProject = dataStateProject.Clone());
                    else queuedProject.Deleted = dataStateProject.Deleted;
                    session.Restamp(queuedProject);

                    // local delete
                    if (dataStateProject != null) _dataState.GetProjects()!.Remove(dataStateProject);
                    _dataState.GetWorkingProjects()!.Remove(workingProject);
                }
                foreach (var row in _dataState.GetWorkingProjects()!.Where(row => row.OrderIndex > workingProject.OrderIndex))
                    RecordCollectionPosition(session, row, row.OrderIndex!.Value - 1);
            }

            _dataState.PublishSave(session);
            // trigger UI update
            _dataState.InvokeDataStateChanged(nameof(EDataRefreshType.Projects));
        }

    }
}
