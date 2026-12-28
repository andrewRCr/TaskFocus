using Microsoft.JSInterop;
using TaskFocusUI.Library.Data.Services.Synchronization;

namespace TaskFocusWeb.Components;

public sealed class WorkspaceSaveGuard(IJSRuntime js, IDataSyncService sync)
{
    private IJSInProcessObjectReference? _module;
    private DotNetObjectReference<WorkspaceSaveGuard>? _receiver;
    private Task? _initialization;
    private CancellationToken _session;
    private bool _keptTask;

    public event Action? Changed;

    public string Status
    {
        get
        {
            var snapshot = sync.SaveSnapshot;
            var schedule = sync.SaveSchedule;
            if (snapshot.Writing) return "Saving…";
            if (schedule.Retrying) return "Not saved. Trying again…";
            if (snapshot.Pending && schedule.Saving) return "Saving…";
            if (snapshot.Pending || _module?.Invoke<bool>("hasEditorChanges") == true) return "Not saved yet";
            return _keptTask ? NotAdded : Saved;
        }
    }

    private const string Saved = "Saved", NotAdded = "New task not added";
    // without its module it can't tell. a new task put aside isn't an edit
    public bool EditsSaved => _module != null && Status is Saved or NotAdded;
    public bool AllSaved => _module != null && Status == Saved;

    public Task Initialize() => _initialization ??= LoadModule();

    private async Task LoadModule()
    {
        _module = await js.InvokeAsync<IJSInProcessObjectReference>("import", "./workspace-save.js");
        _receiver = DotNetObjectReference.Create(this);
        _module.InvokeVoid("initialize", _receiver);
        sync.SaveSnapshotChanged += Update;
        Update();
    }

    private void Update()
    {
        var snapshot = sync.SaveSnapshot;
        if (snapshot.Session.IsCancellationRequested) return;
        bool reset = snapshot.Session != _session;
        _session = snapshot.Session;
        if (reset) _keptTask = false;
        _module?.InvokeVoid("update", snapshot.Pending || _keptTask, reset);
        Changed?.Invoke();
    }

    public void SetKeptTask(bool kept)
    {
        if (_keptTask == kept) return;
        _keptTask = kept;
        Update();
    }

    public int Capture(string key) => _module?.Invoke<int>("capture", key) ?? 0;
    public void Mark(string key, string? value) => _module?.InvokeVoid("mark", key, value ?? "");
    public void ReconcileBaselineText(string key, string? text) =>
        _module?.InvokeVoid("reconcileBaselineText", key, text ?? "");
    public void Rebase(string key, string baseline) => _module?.InvokeVoid("rebase", key, baseline);
    // whether something is typed over the saved value, which is compared with the new one from then on
    public bool KeepTyped(string key, string? baseline) => _module?.Invoke<bool>("keepTyped", key, baseline ?? "") == true;
    public bool Finish(string key, int version, string? resetValue = null) =>
        _module?.Invoke<bool>("finish", key, version, resetValue) ?? true;

    [JSInvokable]
    public void EditorsChanged() => Changed?.Invoke();
}
