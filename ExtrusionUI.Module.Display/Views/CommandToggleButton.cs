using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ExtrusionUI.Module.Display.Views
{
    /// <summary>
    /// ToggleButton whose IsChecked is driven by a binding and whose action is its Command (Start/Stop Capture).
    /// Mouse/touch behave exactly like ToggleButton. UI Automation: the stock peer's Toggle only flips IsChecked
    /// (overwriting the OneWay binding) and never runs the Command; this peer's Invoke and Toggle both execute the
    /// Command (when CanExecute) instead, so automation behaves like a click. A click does not go through the peer,
    /// so the Command never runs twice.
    /// </summary>
    public class CommandToggleButton : ToggleButton
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        internal void ExecuteCommand()
        {
            ICommand cmd = Command;
            if (cmd == null || !IsEnabled) return;
            object p = CommandParameter;
            if (cmd is RoutedCommand rc)
            {
                IInputElement target = CommandTarget ?? this;
                if (rc.CanExecute(p, target)) rc.Execute(p, target);
            }
            else if (cmd.CanExecute(p)) cmd.Execute(p);
        }

        private sealed class Peer : ToggleButtonAutomationPeer, IInvokeProvider, IToggleProvider
        {
            public Peer(CommandToggleButton owner) : base(owner) { }

            public override object GetPattern(PatternInterface patternInterface)
                => patternInterface == PatternInterface.Invoke || patternInterface == PatternInterface.Toggle
                    ? this : base.GetPattern(patternInterface);

            void IInvokeProvider.Invoke() => Run();

            void IToggleProvider.Toggle() => Run();

            ToggleState IToggleProvider.ToggleState
            {
                get
                {
                    bool? c = ((ToggleButton)Owner).IsChecked;
                    return c == true ? ToggleState.On : c == false ? ToggleState.Off : ToggleState.Indeterminate;
                }
            }

            private void Run()
            {
                if (!IsEnabled()) throw new ElementNotEnabledException();
                var owner = (CommandToggleButton)Owner;
                owner.Dispatcher.BeginInvoke(new System.Action(owner.ExecuteCommand));   // async like ButtonAutomationPeer
            }
        }
    }
}
