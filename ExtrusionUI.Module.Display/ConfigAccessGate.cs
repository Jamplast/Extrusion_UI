using System.Threading.Tasks;

namespace ExtrusionUI.Module.Display
{
    /// <summary>
    /// Decides whether the Machine configuration screen may be opened (the Settings panel asks before navigating).
    /// A PIN prompt can be added later by registering another implementation in DisplayModule; nothing else changes.
    /// </summary>
    public interface IConfigAccessGate
    {
        Task<bool> RequestAccessAsync();
    }

    /// <summary>No PIN (current behaviour): always allowed.</summary>
    public sealed class OpenConfigAccessGate : IConfigAccessGate
    {
        public Task<bool> RequestAccessAsync() => Task.FromResult(true);
    }
}
