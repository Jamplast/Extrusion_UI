using ExtrusionUI.Module.Display.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace ExtrusionUI.Module.Display.Views
{
    /// <summary>Machine configuration flyout. Live status runs only while it is shown.</summary>
    public partial class ConfigView : UserControl
    {
        public ConfigView()
        {
            InitializeComponent();
            Loaded += (s, e) => (DataContext as ConfigViewModel)?.Activate();
            Unloaded += (s, e) => (DataContext as ConfigViewModel)?.Deactivate();
        }
    }
}
