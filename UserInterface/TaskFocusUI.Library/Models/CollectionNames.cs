using System;

namespace TaskFocusUI.Library.Models
{
    internal interface ICollectionWriteModel
    {
        string Name { get; set; }
        DateTimeOffset ClientLastUpdated { get; set; }
        DateTimeOffset ServerLastUpdated { get; set; }
    }

    public static class CollectionNames
    {
        public const int ProjectLimit = 128;
        public const int ContextLimit = 50;

        public static int Limit(bool project) => project ? ProjectLimit : ContextLimit;

        public static bool TooLong(string? name, bool project) => name?.Trim().Length > Limit(project);

        public static string? LengthError(string? name, bool project) =>
            TooLong(name, project) ? $"Enter up to {Limit(project)} characters." : null;

        internal static bool IsInvalid(string? name, bool project) =>
            string.IsNullOrWhiteSpace(name) || TooLong(name, project);

        // keep padding on creates that fit the existing POST
        internal static string ForCreate(string name, bool project) => name.Length > Limit(project) ? name.Trim() : name;
    }
}
