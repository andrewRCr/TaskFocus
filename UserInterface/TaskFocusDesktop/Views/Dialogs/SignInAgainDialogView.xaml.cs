using System.Windows.Controls;
using System.Windows.Threading;

namespace TaskFocusDesktop.Views.Dialogs
{
    /// <summary>
    /// interaction logic for SignInAgainDialogView.xaml
    /// </summary>
    public partial class SignInAgainDialogView : UserControl
    {
        public SignInAgainDialogView()
        {
            InitializeComponent();
            // the dialog host puts the cursor in the first box at background priority, so this has to come after it
            Loaded += (_, _) => Dispatcher.InvokeAsync(PasswordInput.Focus, DispatcherPriority.ContextIdle);
        }
    }
}
