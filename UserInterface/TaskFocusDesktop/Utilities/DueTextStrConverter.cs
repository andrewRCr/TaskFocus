using System;
using System.Globalization;
using System.Windows.Data;

namespace TaskFocusDesktop.Utilities
{
    // the due date, and the day it is told from
    class DueTextStrConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is not [DateTime due, DateTime today]) return string.Empty;
            if (due == today) return "Today";
            if (due == today.AddDays(1)) return "Tomorrow";
            if (due == today.AddDays(-1)) return "Yesterday";
            // in English, like the words beside it
            return due.ToString(due.Year == today.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
