using System;

namespace TaskFocusUI.Library.Models
{
    public static class DemoAccount
    {
        public static bool IsDemo(string? accountId) => accountId?.StartsWith("demo-", StringComparison.Ordinal) == true;
    }
}
