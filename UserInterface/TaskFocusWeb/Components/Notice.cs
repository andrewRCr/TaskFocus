using MudBlazor;

namespace TaskFocusWeb.Components;

// an alert that screen readers announce: errors and warnings at once, the rest politely
public class Notice : MudAlert
{
    protected override void OnParametersSet()
    {
        base.OnParametersSet();
        UserAttributes["role"] = Severity is Severity.Error or Severity.Warning ? "alert" : "status";
    }
}
