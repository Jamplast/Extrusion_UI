using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ExtrusionUI.Logic.Ingest;

namespace ExtrusionUI.Logic.SerialCommunications
{
    /// <summary>One call per ingest batch, on the ingest consumer thread. The span is only valid during the call.</summary>
    public delegate void DiameterSamplesHandler(ReadOnlySpan<DiameterSample> samples);

    public interface ISerialService
    {
        List<SerialPortClass> GetSerialPortList();

        /// <summary>Snapshot of the ingest engine (null on the legacy path or before connect).</summary>
        IngestStats? GetIngestStats();
        string IngestDescription { get; }
        long HandlerExceptions { get; }

        void ConnectToSerialPort(string portName, int deviceId);

        event EventHandler X_DiameterChanged;
        event EventHandler Y_DiameterChanged;

        /// <summary>
        /// Typed batch path (ingest engine only). While anything is subscribed, the engine does NOT raise the
        /// per-sample string events X_/Y_DiameterChanged; the legacy read path still raises only those.
        /// </summary>
        event DiameterSamplesHandler DiameterSamples;
        event EventHandler SpoolerDataChanged;
        event EventHandler TraverseDataChanged;
        event EventHandler GeneralDataChanged;
        event EventHandler SerialBufferSizeChanged;

        bool IsSimulationModeActive { get; set; }
        int SerialBufferSize { get; }

        void SendSerialData(SerialCommand command);
        Task<SerialCommand> CheckIfDeviceExists(string portName, string[] deviceTypes);
    }
}
