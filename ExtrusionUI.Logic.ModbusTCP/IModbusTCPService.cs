using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jamplast.MachineLink;

namespace ExtrusionUI.Logic.ModbusTCP
{
    public interface IModbusTCPService
    {
        void Start();

        event EventHandler RunStatusChanged;

        /// <summary>The live machine link (connection state, last raw status, events) for status displays.</summary>
        IMachineLink Link { get; }

        /// <summary>Reason for the last drop to Disconnected since the link last connected (null while connected / none).</summary>
        string LastConnectionError { get; }
    }
}
