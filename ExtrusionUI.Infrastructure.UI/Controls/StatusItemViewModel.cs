namespace ExtrusionUI.Infrastructure.UI.Controls
{
    /// <summary>
    /// Read-only status reported by a device (e.g. Traverse Motion Status). The settings flyout shows it as text in the
    /// normal label/value row: no input box, no keypad. Value is only written from device messages; UI_IntelligenceService
    /// never saves or sends a status item.
    /// </summary>
    public class StatusItemViewModel : ViewModelBase
    {
        public string Unit { get; set; }
    }
}
