using System.Globalization;
using System;
using System.Windows.Data;

namespace TaskFocusDesktop.Utilities
{
    class DueTextColorConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value != null)
            {
                DateTime? nullableDueDateValue = (DateTime)value;
                if (nullableDueDateValue != null)
                {
                    DateTime dueDateValue = (DateTime)value;
                    if (dueDateValue == DateTime.Today) { return "#6fcf7c"; }  // success green
                    else if (dueDateValue < DateTime.Today) { return "#ff8795"; }  // error red
                    else return "#ececf1";  // foreground main
                }
            }
            return "#ececf1"; // default: foreground main
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
