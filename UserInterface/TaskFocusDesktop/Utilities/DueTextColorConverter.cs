using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TaskFocusDesktop.Utilities
{
    // the due date, and the day it is told from
    class DueTextColorConverter : IMultiValueConverter
    {
        private static readonly Brush DueToday = Frozen(0x6f, 0xcf, 0x7c);  // success green
        private static readonly Brush Overdue = Frozen(0xff, 0x87, 0x95);  // error red
        private static readonly Brush Later = Frozen(0xec, 0xec, 0xf1);  // foreground main

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is not [DateTime due, DateTime today] || due > today ? Later : due == today ? DueToday : Overdue;

        // one that isn't frozen would keep every row that ever showed it
        private static Brush Frozen(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
