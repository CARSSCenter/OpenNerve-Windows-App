using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Timers;
using System.Xml.Linq;
using MathNet.Numerics.IntegralTransforms;
using ScottPlot;
using ScottPlot.Hatches;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Networking;
using Windows.Networking.NetworkOperators;
using Windows.Storage.Streams;
using static System.Runtime.InteropServices.JavaScript.JSType;
using System.Security.Cryptography;

//For single write queue refactor
using System.Threading.Channels;
using System.Threading;
using Windows.ApplicationModel.ConversationalAgent;

namespace controller
{
    public partial class Form1 : Form
    {
        private DeviceSelectionForm? _selectionForm;
        private bool _disconnecting = false;

        private Form1() { InitializeComponent(); } // designer only

        public Form1(ulong deviceAddress, byte[] advData, DeviceSelectionForm selectionForm)
        {
            InitializeComponent();
            this.FormClosing += Form1_FormClosing;
            _selectionForm = selectionForm;
            address = deviceAddress;
            Array.Copy(advData, bAdv, Math.Min(advData.Length, bAdv.Length));
        }
        private static ulong address = 0;
        private static BluetoothLEDevice BLEDevice;
        private GattDeviceService? nusService;
        private GattCharacteristic? txCharacteristic = null;
        private GattCharacteristic? rxCharacteristic = null;
        private const byte START_MANUAL_THERAPY = 0xA5;
        private const byte STOP_MANUAL_THERAPY = 0xA6;
        private const byte GET_SENSOR = 0xA9;
        private const byte GET_HPARS = 0xAA;
        private const byte GET_SPARS = 0xAC;
        private const byte SET_SPARS = 0xAD;
        private const byte AUTH = 0xF0;
        private const byte GET_BLEPARS = 0xF1;
        private const byte SET_BLEPARS = 0xF2;
        private const byte MEASURE_IMPEDANCE = 0xA7;
        private const byte READ_IPG_LOG = 0xAE;
        private const byte ERASE_IPG_LOG = 0xAF;
        private const byte GET_RTC = 0xB0;
        private const byte SET_RTC = 0xB1;
        private const byte SHUTDOWN_SYSTEM = 0xA0;
        private static int PacketLen = 100;
        private static int PacketCnt = 100;
        private double[] EMGdata = new double[PacketLen * PacketCnt]; //10,000
        private float sampleRate = 6400; // Hz
        private int DecValue = 38;
        private int FFTsize = 256; //10000/DecValue = 263
        private int inMaxValue = 3; //mV
        private int outMaxValue = 4; //mV
        private int DECPeriod = (int)(1000 * 38 / 2000); // in msec, 1000 * DecValue / sampleRate        
        private string currentDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath)!, @"..\..\..\..\"));

        //Location of private key for Admin mode
        private string private_key_path = @"secrets\admin_priv_d_hex.txt";

        private static byte[] bAdv = new byte[24];
        private static byte[] bResponse;
        public static int PMode = 0;
        private static string[] stimdata = { "n", "n", "n", "n", "n", "n", "n", "n" };
        private bool bConnected;
        private bool bReceived;    //Turns true every time there is a new message received from BLE
        private SerialPort port;
        private List<byte> usbRxBuffer = new List<byte>();

        //Tag for whether to use Bluetooth or USB
        private static bool useBluetooth = true;
        private const int UsbBaudRate = 115200;
        private const int UsbReplyTimeoutMs = 1500; // IPG services its UART only every ~1 s while BLE-connected
        private readonly AutoResetEvent _usbReplyEvent = new(false);
        private volatile int _usbAwaitOpcode = -1; // opcode the USB writer is waiting on, -1 = none

        //Flag forGen1 or gen2
        private static int BoardGen = 2;
        private string FWVersion;

        // CSV logging support
        private StreamWriter csvWriter = null;
        private bool isSaving = false;
        private ushort[] packetRaw = new ushort[100];  // per-packet
        private double[] bufferRaw = new double[10000]; // reconstructed full buffer
        private readonly object csvLock = new object();

        // ######## DATA QUEUE ########
        private readonly ConcurrentQueue<(byte[] data, long timestampMs)> dataQueue = new();
        private readonly AutoResetEvent dataEvent = new(false);

        // ######## BLE WRITE QUEUE #######
        private readonly ConcurrentQueue<byte[]> writeQueue = new();
        private readonly AutoResetEvent writeEvent = new(false);
        private CancellationTokenSource bleWorkerCts;
        private Task processingTask;
        private Task writingTask;

        //I2C variables
        private readonly byte[] AddrSt = [0x18, 0x19];
        private readonly byte[] AddrGtSp = [0x18, 0x19];
        private const int XLF = 10;
        private const int DecFactor = XLF / 5;
        private const int dIncX10 = 2;
        private const byte ACC_START = 0x47;
        private const byte ACC_GET = 0x48;
        private const byte ACC_STOP = 0x49;
        private int XLN;
        private bool bXLFirst;
        private int StartX; //initial X value
        System.Timers.Timer XLtimer = new System.Timers.Timer();

        // XLR rolling display buffer
        private const int XlrDisplaySec = 30;
        private const int XlrDisplayRate = 5;  // Hz (dIncX10=2 → 0.2 s/sample)
        private const int XlrBufSize = XlrDisplaySec * XlrDisplayRate; // 150 entries
        private double[] _xlrTimes = new double[XlrBufSize];
        private double[] _xlrMags = new double[XlrBufSize];
        private int _xlrHead = 0;
        private int _xlrCount = 0;

        private int PlotLen = 60; //Seconds to plot for

        // Rolling display buffer
        private double[] _rollBuf;
        private int _rollHead = 0;
        private int _rollCount = 0;

        // DC tracking (EMA — primes the HP filter at startup to avoid large transient)
        private double _dcEstimate = 0.0;
        private const double DcAlpha = 0.001;

        // Persistent biquad filter states (reset in ResetSignalState)
        private BiquadState _hpFilter = new BiquadState();
        private BiquadState _lpFilter = new BiquadState();
        private BiquadState _notchFilter = new BiquadState();

        //EMG / ECG / ENG etc.
        private enum SignalMode
        {
            EMG1 = 3,
            EMG2 = 4,
            ECGH = 1,
            ECGR = 2,
            XL = 5
        }
        private SignalMode CurrentSignalMode = SignalMode.ECGR;

        //Impedance
        private double currentZ = 0.0;

        //Nerve block
        private bool useVNBlock = false;

        System.Timers.Timer BLEtimer = new System.Timers.Timer();

        // IPG log download state
        private bool AutoLogEnabled = false;  // set to true to enable auto-download/erase on connect and quit
        private bool _logDownloadInProgress = false;
        private bool _logEraseInProgress = false;
        private bool _pendingDisconnect = false;
        private readonly List<string> _ipgLogEntries = new();
        private readonly Dictionary<Control, bool> _savedControlEnabled = new();

        //For single write queue refactor
        private readonly Channel<byte[]> _txChannel =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        private CancellationTokenSource? _txCts;
        private Task? _txLoopTask;
        private bool txNotifyEnabled = false;

        private void StartTxLoop()//Start the write loop
        {
            _txCts?.Cancel();
            _txCts = new CancellationTokenSource();
            _txLoopTask = Task.Run(() => TxLoopAsync(_txCts.Token));
        }

        private async Task StopTxLoopAsync() //Stop the write loop
        {
            if (_txCts == null) return;
            _txCts.Cancel();
            try { if (_txLoopTask != null) await _txLoopTask; }
            catch { /* swallow */ }
            finally { _txCts = null; _txLoopTask = null; }
        }

        private void XLtimer_Elapsed(object sender, ElapsedEventArgs e)
        {
            byte[] data;
            data = [ACC_GET, 1, AddrGtSp[XLN]];
            Sending(data);
        }

        private void bView_Click(object sender, EventArgs e)
        {
            if (bView.Text == "Start Measuring")
            {
                bView.Text = "Stop Measuring";
                //bSave.Enabled = false;
                groupSignalMode.Enabled = false;
                chkSave.Enabled = false;
                byte EMGch = (byte)CurrentSignalMode;

                if (EMGch != 5) ResetSignalState();   // allocate buffer + reset filters

                formsPlot1.Plot.Clear();
                formsPlot1.Plot.Axes.SetLimitsX(0, PlotLen); //sec (PlotLen set by ResetSignalState)

                isSaving = chkSave.Checked;
                if (isSaving)
                {
                    string dateStr = DateTime.Now.ToString("yyyy-MM-dd");
                    string timeStr = DateTime.Now.ToString("HH:mm:ss");

                    // ----- Build filename from the textbox -----
                    string fname = txtFname.Text.Trim();
                    if (string.IsNullOrWhiteSpace(fname))
                    {
                        fname = "Data_" + dateStr + timeStr;
                    }
                    if (!fname.EndsWith(".csv"))
                        fname += ".csv";

                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string fullPath = Path.Combine(desktop, fname);

                    if (File.Exists(fullPath))
                    {
                        string stem = Path.GetFileNameWithoutExtension(fname);
                        string ext = Path.GetExtension(fname);
                        int n = 1;
                        do { fullPath = Path.Combine(desktop, $"{stem}_{n++}{ext}"); }
                        while (File.Exists(fullPath));
                    }

                    csvWriter = new StreamWriter(fullPath, append: false);

                    // ----- Write file header -----
                    // The saved samples are the raw stream at sampleRate. Decimation only
                    // applies to the on-screen plot, so its rate is labelled as such.
                    double displayFs = sampleRate / (double)DecValue;

                    csvWriter.WriteLine($"Date,{dateStr}");
                    csvWriter.WriteLine($"Start Time,{timeStr}");
                    csvWriter.WriteLine($"Signal Type,{CurrentSignalMode.ToString()}");
                    csvWriter.WriteLine("CSV Format Version,2");
                    csvWriter.WriteLine($"Sample Rate (raw),{sampleRate}");
                    if (EMGch != 5)   // sensor (ECG/EMG) recordings; accelerometer files use their own row layout
                    {
                        csvWriter.WriteLine($"Saved Sample Rate (Hz),{sampleRate}");
                        csvWriter.WriteLine($"Decimation Factor (display only),{DecValue}");
                        csvWriter.WriteLine($"Display Fs (after DEC),{displayFs}");
                        csvWriter.WriteLine("Rows per packet,timestamp/packet/packet number (0-99 from firmware); timestamp/raw ADC values; timestamp/raw minus packet mean");
                    }
                    csvWriter.WriteLine("Event rows,timestamp/event/STIM_ON or STIM_OFF when the IPG confirms the command");
                    csvWriter.WriteLine("----------------------------------------------------");
                    csvWriter.Flush();
                }

                byte[] bSampleRate = BitConverter.GetBytes(sampleRate);
                if (EMGch == 5)
                {
                    bXLFirst = true;
                    byte[] data = [ACC_START, 2, XLF, AddrSt[XLN]];
                    Sending(data);
                }
                else
                {
                    byte[] data = [GET_SENSOR, 5, EMGch, bSampleRate[0], bSampleRate[1], bSampleRate[2], bSampleRate[3]];
                    Sending(data);
                }

                labelTX.Text = "Getting Data";
                Debug.WriteLine("TX Getting Data");
            }
            else
            {
                bView.Text = "Start Measuring";
                //bSave.Enabled = true;
                groupSignalMode.Enabled = true;
                chkSave.Enabled = true;
                labelTX.Text = "Stopped Data";

                byte EMGch = (byte)CurrentSignalMode;
                if (EMGch == 5)
                {
                    Debug.WriteLine("Stopping XLR");
                    XLtimer.Enabled = false;
                    byte[] data = [ACC_STOP, 1, AddrGtSp[XLN]];
                    Sending(data);
                }
                else
                {
                    Debug.WriteLine("Stopping Sensor");
                    byte[] data = { GET_SENSOR, 0x01, 0x00 };
                    Sending(data);
                }

                if (isSaving)
                {
                    // --- STOP SAVING ---
                    //bSave.Text = "Start Saving";
                    bView.Enabled = true;
                    groupSignalMode.Enabled = true;
                    labelTX.Text = "Stopped Data";
                    lock (csvLock)
                    {
                        isSaving = false;
                        csvWriter?.Flush();
                        csvWriter?.Close();
                        csvWriter = null;
                    }
                }
            }
        }
        private void BLEtimer_Elapsed(object sender, ElapsedEventArgs e)
        {
            //Debug.WriteLine("BLE Timer Elapsed, bReceived=" + bReceived + ", bConnected=" + bConnected);
            if (bReceived)
            {
                //Debug.WriteLine("Resetting bReceived");
                bReceived = false;
            }
            else if (bConnected)
            {
                //Debug.WriteLine("Sending Connect+ ask");
                byte[] data = [GET_BLEPARS, 0x00];
                Sending(data);
                bConnected = false;
            }
            else
            {
                Debug.WriteLine("BLE Timer Issue, disconnecting");
                DoDisconnect();
            }
        }
        private void bDisconnect_Click(object sender, EventArgs e)
        {
            Debug.WriteLine("Disconnecting...");
            this.Close();  // routes through Form1_FormClosing → log download → erase → DoDisconnect
        }

        private void bDownloadLogs_Click(object sender, EventArgs e)
        {
            Debug.WriteLine("Manual log download requested");
            StartLogDownload(eraseAfter: false); // no-op if already in progress (guard inside)
        }

        private void bClearLogs_Click(object sender, EventArgs e)
        {
            if (_logDownloadInProgress || _logEraseInProgress) return;
            _logEraseInProgress = true;
            Debug.WriteLine("--- IPG Log Erase Sent (manual) ---");
            byte[] eraseCmd = [ERASE_IPG_LOG, 0x00];
            Sending(eraseCmd);
        }

        private void Shutdown_Click(object sender, EventArgs e)
        {
            if (bView.Text == "Stop Measuring") bView.PerformClick(); // stops sensor/XL stream + closes CSV
            Sending([STOP_MANUAL_THERAPY, 0x00]);                     // also covers VNB block
            Debug.WriteLine("TX Shutdown");
            labelTX.Text = "Shutdown";
            labelRX.Text = "";
            Shutdown.Enabled = false;
            Sending([SHUTDOWN_SYSTEM, 0x00]);
        }

        // Probes every COM port with GET_RTC on a temporary SerialPort, independent of the BLE session
        // and the chkUSB transport. Any valid 0xB0 reply (real RTC or USER_CLASS_ERR) proves the USB-C link.
        private async void bTestUSB_Click(object sender, EventArgs e)
        {
            Debug.WriteLine("TX Test USB");
            labelTX.Text = "Test USB";
            labelRX.Text = "Testing USB...";
            bTestUSB.Enabled = false;
            var (_, result) = await Task.Run(ProbeUsbPorts);
            Debug.WriteLine("RX Test USB: " + result);
            labelRX.Text = result;
            bTestUSB.Enabled = !_logDownloadInProgress && !_logEraseInProgress;
        }

        private (string? PortName, string Message) ProbeUsbPorts()
        {
            string[] ports = SerialPort.GetPortNames();
            if (ports.Length == 0) return (null, "No COM ports found");

            byte[] frame = BuildFrame([GET_RTC, 0x00]);
            var tried = new List<string>();
            foreach (string name in ports)
            {
                if (port != null && port.IsOpen && port.PortName == name)
                {
                    Debug.WriteLine($"USB test: skipping {name} (in use by USB transport)");
                    continue;
                }
                tried.Add(name);
                try
                {
                    using var sp = new SerialPort(name, UsbBaudRate, Parity.None, 8, StopBits.One) { WriteTimeout = 200 };
                    sp.Open();
                    sp.DiscardInBuffer();
                    sp.Write(frame, 0, frame.Length);
                    Debug.WriteLine($"USB test TX {name}: " + BitConverter.ToString(frame));

                    // IPG polls the debug UART only every ~1 s while BLE-connected (BLE_ACCESS_TIME_MS)
                    var rx = new List<byte>();
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1500)
                    {
                        int n = sp.BytesToRead;
                        if (n == 0) { Thread.Sleep(10); continue; }
                        byte[] buf = new byte[n];
                        sp.Read(buf, 0, n);
                        rx.AddRange(buf);
                        if (TryParseResponse(rx, GET_RTC, out byte status, out byte[] payload))
                        {
                            Debug.WriteLine($"USB test RX {name}: " + BitConverter.ToString(rx.ToArray()));
                            if (status == 0x00 && payload.Length == 6)
                                return (name, $"USB OK on {name} - IPG RTC 20{payload[0]:D2}-{payload[1]:D2}-{payload[2]:D2} {payload[3]:D2}:{payload[4]:D2}:{payload[5]:D2}");
                            if (status == 0xF3)
                                return (name, $"USB OK on {name} (link works, not authenticated)");
                            return (name, $"USB OK on {name} (status 0x{status:X2})");
                        }
                    }
                    Debug.WriteLine($"USB test {name}: no valid reply, got " + BitConverter.ToString(rx.ToArray()));
                }
                catch (Exception ex) { Debug.WriteLine($"USB test {name}: {ex.Message}"); }
            }
            return (null, tried.Count == 0 ? "No free COM ports to test" : $"No USB response (ports tried: {string.Join(", ", tried)})");
        }

        // Finds a response frame [op, len, status, payload..., crc16 LE] for expectedOp with a valid CRC
        private static bool TryParseResponse(List<byte> buf, byte expectedOp, out byte status, out byte[] payload)
        {
            status = 0;
            payload = [];
            for (int start = 0; start + 5 <= buf.Count; start++)
            {
                if (buf[start] != expectedOp) continue;
                int len = buf[start + 1];
                int frameLen = 3 + len + 2;
                if (start + frameLen > buf.Count) continue;
                byte[] frame = buf.GetRange(start, frameLen).ToArray();
                ushort crc = Crc16Ccitt(frame, frameLen - 2);
                if ((frame[frameLen - 2] | (frame[frameLen - 1] << 8)) != crc) continue;
                status = frame[2];
                payload = frame[3..(3 + len)];
                return true;
            }
            return false;
        }
        private void ReportParameterError(TextBox input, string message)
        {
            StimInputValidation.MarkInvalid(input);
            labelRX.Text = message;
        }

        private void bGet_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x32]; // Get PA
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtC1.Text = "";
            txtC2.Text = "";
            txtPA.Text = "";
            txtPW.Text = "";
            txtPF.Text = "";
            txtPR.Text = "";
            txtTN.Text = "";
            txtTF.Text = "";
            PMode = 9;
            Sending(data);
        }
        private void bSendC1_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtC1, "Cathode", 1, 4, out var cathodeChannel, ReportParameterError))
            {
                return;
            }

            byte st = (byte)cathodeChannel;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x39, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendC2_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtC2, "Anode", 1, 4, out var anodeChannel, ReportParameterError))
            {
                return;
            }

            byte st = (byte)anodeChannel;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x30, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendPA_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseDecimal(txtPA, "Amplitude", 0m, 5m, out var amplitude, ReportParameterError))
            {
                return;
            }

            byte st = (byte)(amplitude * 10);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x32, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendPW_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtPW, "Pulse width", 100, 1000, out var pulseWidth, ReportParameterError))
            {
                return;
            }

            byte st = (byte)(pulseWidth / 50);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x33, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendPF_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtPF, "Frequency", 1, 1200, out var frequency, ReportParameterError))
            {
                return;
            }

            byte st1 = (byte)(frequency % 256);
            byte st2 = (byte)(frequency / 256);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x34, st1, st2];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendPR_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtPR, "Ramp", 0, 10, out var ramp, ReportParameterError))
            {
                return;
            }

            PMode = 1; //+ RampUp = st
            byte st = (byte)ramp;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x35, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendTN_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtTN, "Train on", 10, 300, out var trainOn, ReportParameterError))
            {
                return;
            }

            byte st = (byte)(trainOn / 10);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x37, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bSendTF_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtTF, "Train off", 0, 300, out var trainOff, ReportParameterError))
            {
                return;
            }

            byte st = (byte)(trainOff / 10);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x38, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }
        private void bGetC1_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x39]; // Get C1
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtC1.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetC2_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x30]; // Get C2
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtC2.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetPA_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x32]; // Get PA
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtPA.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetPW_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x33]; // Get PW
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtPW.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetPF_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x34]; // Get PF
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtPF.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetPR_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x35]; // Get PR
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtPR.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetTN_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x37]; // Get TN
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtTN.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bGetTF_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x38]; // Get TF
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtTF.Text = "";
            PMode = 0;
            Sending(data);
        }
        private void bStimOn_Click(object sender, EventArgs e)
        {
            if (bStimOn.Text == "Stim On")
            {
                bStimOn.Enabled = false;
                Debug.WriteLine("TX Stim On");
                labelTX.Text = "Stim On";
                labelRX.Text = "";
                byte[] data = [START_MANUAL_THERAPY, 0x00];
                if (useVNBlock)
                {
                    data = [START_MANUAL_THERAPY, 0x01, 0x01];
                }
                Sending(data);
            }
            else
            {
                bStimOn.Enabled = false;
                Debug.WriteLine("TX Stim Off");
                labelTX.Text = "Stim Off";
                labelRX.Text = "";
                byte[] data = [STOP_MANUAL_THERAPY, 0x00];
                Sending(data);
            }
        }

        private static ushort Crc16Ccitt(byte[] data, int length)
        {
            const ushort polynomial = 0x1021; // CRC-16/CCITT-FALSE polynomial
            ushort crc = 0xFFFF; // Initial value
            for (int j = 0; j < length; j++)
            {
                crc ^= (ushort)(data[j] << 8); // Shift the current byte to the high bits and XOR with CRC
                for (int i = 0; i < 8; i++) // Perform 8 bit-shifting operations per byte
                {
                    if ((crc & 0x8000) != 0) // If the highest bit is 1
                    { crc = (ushort)((crc << 1) ^ polynomial); }
                    else
                    { crc <<= 1; }
                }
            }
            return crc;
        }

        // Appends the CRC16 (little-endian) to a command
        private static byte[] BuildFrame(byte[] data)
        {
            ushort crc = Crc16Ccitt(data, data.Length);
            byte[] packet = new byte[data.Length + 2];
            Array.Copy(data, packet, data.Length);
            packet[data.Length] = (byte)(crc & 0xFF);
            packet[data.Length + 1] = (byte)((crc >> 8) & 0xFF);
            return packet;
        }

        private void Sending(byte[] data)
        {
            if (_logDownloadInProgress && data.Length > 0)
            {
                var op = data[0];
                if (op != READ_IPG_LOG && op != ERASE_IPG_LOG)
                {
                    Debug.WriteLine($"Blocked IPG command 0x{op:X2} during log download.");
                    return;
                }
            }

            byte[] packet = BuildFrame(data);

            if (useBluetooth)
            {
                try
                {
                    if (BLEDevice != null)
                    {
                        //Debug.WriteLine("Sending CRC byte via BLE: " + data[0]);
                        QueueSendToRemote(packet);
                    }
                    else
                    { Debug.WriteLine("BLEDevice is null"); DoDisconnect(); }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"BLE Error: {ex.Message}");
                }
            }
            else
            {
                // Queued so the writer task can send one command at a time and wait for its reply
                writeQueue.Enqueue(packet);
                writeEvent.Set();
            }
        }
        public async Task ConnectAsync()
        {
            try
            {
                BLEDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                if (!BLEDevice.DeviceInformation.Pairing.IsPaired)
                {
                    var customPairing = BLEDevice.DeviceInformation.Pairing.Custom;
                    //var pairing = BLEDevice.DeviceInformation.Pairing.Custom;
                    customPairing.PairingRequested += (sender, args) =>
                    {
                        Debug.WriteLine($"Pairing requested: {args.PairingKind}");
                        if (args.PairingKind == DevicePairingKinds.ProvidePin)
                        { args.Accept("000000"); }
                        else
                        { args.Accept(); }
                    };
                    var result = await customPairing.PairAsync(DevicePairingKinds.ProvidePin);
                    if (result.Status == DevicePairingResultStatus.Paired)
                    {
                        Debug.WriteLine("Paired. Waiting for ATT/GATT stabilization...");
                        await Task.Delay(500);  // 300�800 ms works best
                        //TODO see if I can remove this to speed up handshake
                    }
                    if (result.Status != DevicePairingResultStatus.Paired)
                    {
                        Debug.WriteLine($"Pairing failed: {result.Status}");
                        DoDisconnect();
                        return;
                    }
                }
                if (BLEDevice.ConnectionStatus != BluetoothConnectionStatus.Connected)
                {
                    if (BLEDevice.DeviceInformation.Pairing.IsPaired)
                    {
                        DeviceUnpairingResult dupr = await BLEDevice.DeviceInformation.Pairing.UnpairAsync();
                        while (dupr.Status != DeviceUnpairingResultStatus.Unpaired)
                        {
                            Application.DoEvents();
                        }
                        var customPairing = BLEDevice.DeviceInformation.Pairing.Custom;
                        customPairing.PairingRequested += (sender, args) =>
                        {
                            if (args.PairingKind == DevicePairingKinds.ProvidePin)
                            {
                                args.Accept("000000");
                            }
                            else
                            {
                                args.Accept();
                            }
                        };
                        var result = await customPairing.PairAsync(DevicePairingKinds.ProvidePin);
                        if (result.Status != DevicePairingResultStatus.Paired)
                        {
                            Debug.WriteLine("Pairing 2 failed");
                            DoDisconnect();
                            return;
                        }
                        if (BLEDevice.ConnectionStatus != BluetoothConnectionStatus.Connected)
                        {
                            Debug.WriteLine("Failed to Connect");
                            DoDisconnect();
                            return;
                        }
                    }
                }
                var gattServicesResult = await BLEDevice.GetGattServicesAsync();
                nusService = null;
                if (gattServicesResult.Status == GattCommunicationStatus.Success)
                {
                    Debug.WriteLine($"Found {gattServicesResult.Services.Count} GATT services.");
                    foreach (var service in gattServicesResult.Services)
                    {
                        if (service.Uuid == Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E")) // UUID
                        {
                            nusService = service;
                            Debug.WriteLine($"Found target service: {service.Uuid}");

                            GattCharacteristicsResult characteristicsResult;
                            characteristicsResult = await nusService.GetCharacteristicsAsync();

                            for (int i = 0; i < 5; i++)
                            {
                                if (characteristicsResult.Status == GattCommunicationStatus.Success)
                                {
                                    Debug.WriteLine("Gatt communication success: " + characteristicsResult.Status);
                                    break;
                                }
                                else
                                {
                                    Debug.WriteLine($"Characteristic attempt {i + 1}/5: {characteristicsResult.Status}");
                                    await Task.Delay(200);
                                    characteristicsResult = await nusService.GetCharacteristicsAsync();
                                }
                            }

                            txCharacteristic = null;
                            rxCharacteristic = null;
                            if (characteristicsResult.Status != GattCommunicationStatus.Success)
                            {
                                Debug.WriteLine("Failed to retrieve characteristics.");
                                Debug.WriteLine($"Characteristic discovery failed. Status: {characteristicsResult.Status}, Protocol: {characteristicsResult.ProtocolError}");
                                DoDisconnect();
                                return;
                            }
                            foreach (var characteristic in characteristicsResult.Characteristics)
                            {
                                if (characteristic.Uuid == Guid.Parse("6E400003-B5A3-F393-E0A9-E50E24DCCA9E")) // TX UUID
                                {
                                    Debug.WriteLine("TX Characteristic found.");
                                    var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                                        GattClientCharacteristicConfigurationDescriptorValue.None);
                                    Debug.WriteLine($"TXNone:{status}");
                                    if (status == GattCommunicationStatus.Success)
                                    {
                                        status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                                            GattClientCharacteristicConfigurationDescriptorValue.Notify);
                                        Debug.WriteLine($"TXNotify:{status}");
                                        if (status == GattCommunicationStatus.Success)
                                        {
                                            txCharacteristic = characteristic;
                                            txCharacteristic.ValueChanged -= SendFromRemote;
                                            txCharacteristic.ValueChanged += SendFromRemote;
                                            txNotifyEnabled = true;
                                            Debug.WriteLine("TX added");
                                        }
                                        else
                                        { Debug.WriteLine($"Failed to enable TX: {status}"); DoDisconnect(); }
                                    }
                                    else
                                    { Debug.WriteLine($"Failed to disable TX: {status}"); DoDisconnect(); }
                                }
                                else if (characteristic.Uuid == Guid.Parse("6E400002-B5A3-F393-E0A9-E50E24DCCA9E")) // RX UUID
                                {
                                    rxCharacteristic = characteristic;
                                    Debug.WriteLine("RX Characteristic found.");
                                }
                            }
                            if (rxCharacteristic == null || txCharacteristic == null || !txNotifyEnabled)
                            {
                                Debug.WriteLine("BLE setup incomplete (rx/tx/notify missing). Disconnecting.");
                                DoDisconnect();
                                return;
                            }

                            StartTxLoop();
                            Debug.WriteLine("TX loop started.");
                        }
                    }
                    if (nusService == null || txCharacteristic == null || rxCharacteristic == null)
                    {
                        Debug.WriteLine("Connection failed");
                        DoDisconnect();
                    }
                    else
                    {
                        Debug.WriteLine("TX Admin Mode");
                        labelTX.Text = "Admin Mode";
                        labelRX.Text = "";
                        Debug.WriteLine("Private Key File: " + currentDir + private_key_path);
                        byte[] authPayload = BuildAuthData(currentDir + private_key_path);
                        Sending(authPayload);

                        //Sending(AuthData); //dataIni1
                    }
                }
                else
                {
                    Debug.WriteLine("Failed to get GATT services");
                    DoDisconnect();
                }

                StartWorkers();
                Debug.WriteLine("Started workers");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error: {ex.Message}");
            }
        }

        private void SendFromRemote(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            var reader = DataReader.FromBuffer(args.CharacteristicValue);
            var packet = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(packet);

            if (packet.Length == 0) return;

            //Array.Resize(ref bResponse, (int)reader.UnconsumedBufferLength);
            //reader.ReadBytes(bResponse);

            //For debugging, can show full data packet. But, writing this much slows things down and could cause crashing
            //Debug.WriteLine("RAW: " + BitConverter.ToString(bResponse));

            bReceived = true;
            //Debug.WriteLine("Received BLE packet, bReceived=" + bReceived);

            //Attempt to add response to queue
            dataQueue.Enqueue((packet, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            dataEvent.Set();
            //Debug.WriteLine("Received Data");
        }
        private void StartWorkers()
        {
            bleWorkerCts = new CancellationTokenSource();
            var token = bleWorkerCts.Token;

            processingTask = Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    dataEvent.WaitOne();

                    while (dataQueue.TryDequeue(out var item))
                    {
                        // Handle the packet in a separate function
                        ProcessIncomingPacket(item.data, item.timestampMs);
                    }
                }
            }, token);

            writingTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    writeEvent.WaitOne();

                    while (writeQueue.TryDequeue(out var data))
                    {
                        if (useBluetooth)
                        {
                            if (rxCharacteristic != null)
                            {
                                try
                                {
                                    await rxCharacteristic.WriteValueAsync(data.AsBuffer());
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine("Write error: " + ex);
                                }
                            }
                        }
                        else
                        {
                            // The IPG restarts its UART RX buffer on every packet and only services it
                            // periodically, so a second command sent before the first is answered overwrites it.
                            // Wait for the matching reply (or time out) before sending the next command.
                            try
                            {
                                _usbReplyEvent.Reset();
                                _usbAwaitOpcode = data[0];
                                SendUSB(data);
                                if (!_usbReplyEvent.WaitOne(UsbReplyTimeoutMs))
                                    Debug.WriteLine($"USB reply timeout for 0x{data[0]:X2}");
                            }
                            catch (Exception ex) { Debug.WriteLine("Worker USB Issue: " + ex); }
                            finally { _usbAwaitOpcode = -1; }

                        }
                    }
                }
            }, token);
        }
        // Writes a "timestamp,event,NAME" row to the open CSV, if saving.
        private void LogCsvEvent(long timestampMs, string name)
        {
            lock (csvLock)
            {
                if (isSaving && csvWriter != null)
                {
                    csvWriter.WriteLine($"{timestampMs},event,{name}");
                    csvWriter.Flush();
                }
            }
        }

        private void ProcessIncomingPacket(byte[] bResponse, long packetTs)
        {
            switch (bResponse[0])
            {
                case START_MANUAL_THERAPY:
                    bStimOn.BeginInvoke((Action)(() => bStimOn.Text = "Stim Off"));
                    bStimOn.BeginInvoke((Action)(() => bStimOn.BackColor = System.Drawing.Color.Red));
                    bStimOn.BeginInvoke((Action)(() => bStimOn.Enabled = true));
                    Debug.WriteLine("RX Stim On");
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Stim On"));
                    if (bResponse[2] == 0) LogCsvEvent(packetTs, "STIM_ON"); // only if Status OK
                    break;
                case STOP_MANUAL_THERAPY:
                    bStimOn.BeginInvoke((Action)(() => bStimOn.Text = "Stim On"));
                    bStimOn.BeginInvoke((Action)(() => bStimOn.BackColor = System.Drawing.Color.PaleGreen));
                    bStimOn.BeginInvoke((Action)(() => bStimOn.Enabled = true));
                    Debug.WriteLine("RX Stim Off");
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Stim Off"));
                    if (bResponse[2] == 0) LogCsvEvent(packetTs, "STIM_OFF"); // only if Status OK
                    break;
                case GET_SENSOR:
                    if (bResponse[1] == 0xC9) // 201 bytes
                    {
                        int CurPacket = bResponse[3];
                        for (int i = 0; i < 100; i++)
                        {
                            ushort raw = (ushort)((bResponse[i * 2 + 5] << 8) + bResponse[i * 2 + 4]);
                            EMGdata[CurPacket * PacketLen + i] = Convert.ToDouble(raw);
                            packetRaw[i] = raw;
                            bufferRaw[CurPacket * 100 + i] = raw;
                        }

                        // Update rolling display on every packet for responsive live view
                        UpdateRollingDisplay(CurPacket);

                        lock (csvLock)
                        {
                            if (isSaving && csvWriter != null)
                            {
                                double mean = packetRaw.Average(v => (double)v);
                                var sb = new StringBuilder(3000);
                                // Packet number from the firmware (P-Serial, 0-99), so dropped
                                // BLE packets can be found exactly instead of estimated.
                                sb.Append(packetTs).Append(",packet,").Append(CurPacket).AppendLine();
                                sb.Append(packetTs);
                                foreach (var v in packetRaw) sb.Append(',').Append(v);
                                sb.AppendLine();
                                sb.Append(packetTs);
                                foreach (var v in packetRaw) sb.Append($",{v - mean:F6}");
                                sb.AppendLine();
                                csvWriter.Write(sb.ToString());
                                csvWriter.Flush();
                            }
                        }
                    }
                    else
                    {
                        labelRX.BeginInvoke((Action)(() => labelRX.Text = "Stopped Data"));
                    }
                    break;
                case GET_HPARS: //Get hardware parameters
                    //TODO: different settings and buttons for Gen1 and Gen2
                    string HPar = "" + (char)(bResponse[5]) + (char)(bResponse[6]); //Different switch cases for different parameters. Right now, FW version will continue the handshake

                    //Debug.WriteLine("HPars_ID: " + HPar);
                    switch (HPar)
                    {
                        case "05": //HP05: Get FW Version
                            FWVersion = System.Text.Encoding.ASCII.GetString(bResponse, 7, 6);
                            PMode = 2; //Set MaxA = 5mA
                            labelTX.BeginInvoke((Action)(() => labelTX.Text = "Set MaxA"));
                            Debug.WriteLine("TX Set MaxA");
                            byte[] dataIni4;

                            if (FWVersion == "251226" || BoardGen == 2) //Gen2
                            {
                                dataIni4 = [SET_SPARS, 6, 0x53, 0x50, 0x31, 0x33, 50, 0x00];
                                //groupSineWave.Enabled = true;
                                labelRX.BeginInvoke((Action)(() => labelRX.Text = "FW2-" + FWVersion));
                                this.BeginInvoke((Action)(() => this.Text = this.Text + " FW2-" + FWVersion));
                                Debug.WriteLine("RX " + labelRX.Text);
                            }
                            else //Gen1
                            {
                                dataIni4 = [SET_SPARS, 6, 0x53, 0x50, 0x31, 0x31, 50, 0x00];
                                labelRX.BeginInvoke((Action)(() => labelRX.Text = "FW1-" + FWVersion));
                                this.BeginInvoke((Action)(() => this.Text = this.Text + " FW2-" + FWVersion));
                                Debug.WriteLine("RX " + labelRX.Text);
                            }
                            Sending(dataIni4);

                            break;
                        default:
                            break;
                    }
                    break;
                case GET_SPARS: //Get Stimulation Parameters
                    if (bResponse[5] == 0x30)
                    {
                        switch (bResponse[6])
                        {
                            case 0x32: // Get PA
                                txtPA.BeginInvoke((Action)(() => { txtPA.Text = (Math.Round((((int)bResponse[8] * 256 + (int)bResponse[7]) * 0.1), 1)).ToString(); StimInputValidation.MarkValid(txtPA); }));
                                stimdata[0] = txtPA.Text;
                                if (PMode == 9)
                                {
                                    byte[] data3 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x33];
                                    Sending(data3);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x33: // Get PW
                                txtPW.BeginInvoke((Action)(() => { txtPW.Text = (((int)bResponse[8] * 256 + (int)bResponse[7]) * 50).ToString(); StimInputValidation.MarkValid(txtPW); }));
                                stimdata[1] = txtPW.Text;
                                if (PMode == 9)
                                {
                                    byte[] data4 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x34];
                                    Sending(data4);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x34: // Get PF
                                txtPF.BeginInvoke((Action)(() => { txtPF.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtPF); }));
                                stimdata[2] = txtPF.Text;
                                if (PMode == 9)
                                {
                                    byte[] data5 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x35];
                                    Sending(data5);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x35: // Get PR
                                txtPR.BeginInvoke((Action)(() => { txtPR.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtPR); }));
                                stimdata[3] = txtPR.Text;
                                if (PMode == 9)
                                {
                                    byte[] data7 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x37];
                                    Sending(data7);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }

                                break;
                            case 0x37: // Get TN
                                txtTN.BeginInvoke((Action)(() => { txtTN.Text = (((int)bResponse[8] * 256 + (int)bResponse[7]) * 10).ToString(); StimInputValidation.MarkValid(txtTN); }));
                                stimdata[4] = txtTN.Text;
                                if (PMode == 9)
                                {
                                    byte[] data8 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x38];
                                    Sending(data8);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x38: // Get TF
                                txtTF.BeginInvoke((Action)(() => { txtTF.Text = (((int)bResponse[8] * 256 + (int)bResponse[7]) * 10).ToString(); StimInputValidation.MarkValid(txtTF); }));
                                stimdata[5] = txtTF.Text;
                                if (PMode == 9)
                                {
                                    byte[] data9 = [GET_SPARS, 0x04, 0x53, 0x50, 0x30, 0x39];
                                    Sending(data9);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x39: // Get C1
                                txtC1.BeginInvoke((Action)(() => { txtC1.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtC1); }));
                                stimdata[6] = txtC1.Text;
                                if (PMode == 9)
                                {
                                    byte[] data10 = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x30];
                                    Sending(data10);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            default:
                                break;
                        }
                    }
                    else if (bResponse[5] == 0x31)
                    {
                        switch (bResponse[6])
                        {
                            case 0x30: // Get C2 - stim
                                txtC2.BeginInvoke((Action)(() => { txtC2.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtC2); }));
                                stimdata[7] = txtC2.Text;
                                if (PMode == 9 && useVNBlock)
                                {
                                    byte[] data10 = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x35];
                                    Sending(data10);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x35: // Get VNB Amplitude
                                Debug.WriteLine("VNB Amp: " + (((int)bResponse[8] * 256 + (int)bResponse[7] * 0.1).ToString()));
                                txtVAmp.BeginInvoke((Action)(() => { txtVAmp.Text = (Math.Round((((int)bResponse[8] * 256 + (int)bResponse[7]) * 0.1), 1)).ToString(); StimInputValidation.MarkValid(txtVAmp); }));

                                if (PMode == 9 && useVNBlock)
                                {
                                    byte[] data3 = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x37];
                                    Sending(data3);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }

                                break;
                            case 0x37: // Get VNB frequency
                                Debug.WriteLine("VNB Frequency: " + (((int)bResponse[8] * 256 + (int)bResponse[7]) * 0.1).ToString());
                                txtVfreq.BeginInvoke((Action)(() => { txtVfreq.Text = (Math.Round((((int)bResponse[8] * 256 + (int)bResponse[7]) * 0.1), 1)).ToString(); StimInputValidation.MarkValid(txtVfreq); }));

                                if (PMode == 9 && useVNBlock)
                                {
                                    byte[] data3 = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x38];
                                    Sending(data3);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x38: // Get VNB on time
                                Debug.WriteLine("VNB On Time: " + (((int)bResponse[8] * 256 + (int)bResponse[7])).ToString());
                                txtVon.BeginInvoke((Action)(() => { txtVon.Text = (Math.Round((((int)bResponse[8] * 256.0 + (int)bResponse[7])), 1)).ToString(); StimInputValidation.MarkValid(txtVon); }));
                                if (PMode == 9 && useVNBlock)
                                {
                                    byte[] data3 = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x39];
                                    Sending(data3);
                                }
                                else
                                {
                                    File.WriteAllLines("stim.txt", stimdata);
                                    Debug.WriteLine("RX Get Params");
                                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Get Params"));
                                }
                                break;
                            case 0x39: // Get VNB off time

                                Debug.WriteLine("VNB Off Time: " + (((int)bResponse[8] * 256 + (int)bResponse[7])).ToString());
                                txtVoff.BeginInvoke((Action)(() => { txtVoff.Text = (Math.Round((((int)bResponse[8] * 256.0 + (int)bResponse[7])), 1)).ToString(); StimInputValidation.MarkValid(txtVoff); }));
                                break;
                            case 0x31: // Get VNB cathode
                                txtV1.BeginInvoke((Action)(() => { txtV1.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtV1); }));

                                break;
                            case 0x32: // Get VNB anode
                                txtV2.BeginInvoke((Action)(() => { txtV2.Text = ((int)bResponse[8] * 256 + (int)bResponse[7]).ToString(); StimInputValidation.MarkValid(txtV2); }));

                                break;
                            case 0x33:
                                Debug.WriteLine("Stim Max Safe Amp: " + (((int)bResponse[8] * 256 + (int)bResponse[7] * 0.1).ToString()));
                                break;
                            case 0x34:
                                Debug.WriteLine("Min Safe Impedance: " + ((ushort)(bResponse[4] << 8) + (double)bResponse[3]).ToString());
                                break;
                            case 0x36:
                                Debug.WriteLine("VNB Max Safe Amp: " + (((int)bResponse[8] * 256 + (int)bResponse[7] * 2.0).ToString()));
                                txtMaxVNB.BeginInvoke((Action)(() => txtMaxVNB.Text = (Math.Round((((int)bResponse[8] * 256 + (int)bResponse[7]) * 2.0), 1)).ToString()));
                                break;
                            default:
                                break;
                        }
                    }
                    break;
                case SET_SPARS: //Set params 
                    switch (PMode)
                    {
                        case 0:
                            Debug.WriteLine("RX Set Params");
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = "Set Params"));
                            break;
                        case 1: // set RampDown
                            PMode = 0;
                            if (!StimInputValidation.TryParseInt(txtPR, "Ramp", 0, 10, out var rampDown, ReportParameterError))
                            {
                                break;
                            }

                            byte st = (byte)rampDown;
                            byte[] data12 = [SET_SPARS, 0x06, 0x53, 0x50, 0x30, 0x36, st, 0x00];
                            Sending(data12);
                            break;
                        case 2: // set MaxA
                            PMode = 0;
                            Debug.WriteLine("RX Set MaxA");
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = "Set MaxA"));
                            bDisconnect.BeginInvoke((Action)(() => bDisconnect.Enabled = true));
                            bGet.BeginInvoke((Action)(() => bGet.Enabled = true));
                            bSendC1.BeginInvoke((Action)(() => bSendC1.Enabled = true));
                            bSendC2.BeginInvoke((Action)(() => bSendC2.Enabled = true));
                            bSendPA.BeginInvoke((Action)(() => bSendPA.Enabled = true));
                            bSendPW.BeginInvoke((Action)(() => bSendPW.Enabled = true));
                            bSendPF.BeginInvoke((Action)(() => bSendPF.Enabled = true));
                            bSendPR.BeginInvoke((Action)(() => bSendPR.Enabled = true));
                            bSendTN.BeginInvoke((Action)(() => bSendTN.Enabled = true));
                            bSendTF.BeginInvoke((Action)(() => bSendTF.Enabled = true));
                            bStimOn.BeginInvoke((Action)(() => bStimOn.Enabled = true));
                            bGetC1.BeginInvoke((Action)(() => bGetC1.Enabled = true));
                            bGetC2.BeginInvoke((Action)(() => bGetC2.Enabled = true));
                            bGetPA.BeginInvoke((Action)(() => bGetPA.Enabled = true));
                            bGetPW.BeginInvoke((Action)(() => bGetPW.Enabled = true));
                            bGetPF.BeginInvoke((Action)(() => bGetPF.Enabled = true));
                            bGetPR.BeginInvoke((Action)(() => bGetPR.Enabled = true));
                            bGetTN.BeginInvoke((Action)(() => bGetTN.Enabled = true));
                            bGetTF.BeginInvoke((Action)(() => bGetTF.Enabled = true));
                            bView.BeginInvoke((Action)(() => bView.Enabled = true));
                            bDownloadLogs.BeginInvoke((Action)(() => bDownloadLogs.Enabled = true));
                            bClearLogs.BeginInvoke((Action)(() => bClearLogs.Enabled = true));
                            Debug.WriteLine("TX BLE Pars");
                            labelTX.BeginInvoke((Action)(() => labelTX.Text = "BLE Pars"));
                            byte[] dataIni5 = [GET_BLEPARS, 0x00];
                            Sending(dataIni5);
                            break;
                        case 3: //Measuring impedance
                            PMode = 0;
                            Debug.WriteLine("RX Set Max Amp for Impedance");
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = "Set MaxA"));

                            byte[] dataZ = [MEASURE_IMPEDANCE, 0x00]; // Get Impedance
                            Debug.WriteLine("TX Get Impedance");
                            labelTX.BeginInvoke((Action)(() => labelTX.Text = "Get Impedance"));
                            Sending(dataZ);
                            break;
                        default:
                            break;
                    }
                    break;
                case AUTH: //Admin mode
                    if (bResponse[3] == 0xFF)
                    {
                        Debug.WriteLine("RX Admin Mode");
                        Debug.WriteLine("TX No whitelist");
                        labelRX.BeginInvoke((Action)(() => labelRX.Text = "Admin Mode"));
                        labelTX.BeginInvoke((Action)(() => labelTX.Text = "No whitelist"));
                        byte[] dataIni2 = [SET_BLEPARS, 0x07, 0x30, 0x30, 0x30, 0x30, 0x30, 0x30, 0x00]; // Disable whitelist
                        Sending(dataIni2);
                    }
                    else
                    { Debug.WriteLine("RX NO Admin Mode"); }
                    break;
                case GET_BLEPARS:

                    bConnected = true;
                    //Debug.WriteLine("Got BLEPARS, bConnected=" + bConnected);
                    if (BLEtimer.Enabled)
                    {
                        labelRX.BeginInvoke((Action)(() => labelRX.Text = "Connected+"));
                        if (AutoLogEnabled) StartLogDownload(); // reconnect trigger
                    }
                    else
                    {
                        labelRX.BeginInvoke((Action)(() => labelRX.Text = "Connected")); Debug.WriteLine("RX Connected");
                        BLEtimer.Interval = 30000; // in milliseconds
                        BLEtimer.Elapsed += BLEtimer_Elapsed;
                        BLEtimer.AutoReset = true; // retrigger
                        BLEtimer.Enabled = true;
                        SetIpgRtc();         // sync PC clock to IPG RTC on first connect
                        if (AutoLogEnabled) StartLogDownload();  // first-connect trigger
                    }
                    break;
                case SET_BLEPARS: //Disable whitelist
                    Debug.WriteLine("TX FW Version");
                    labelTX.BeginInvoke((Action)(() => labelTX.Text = "FW Version"));
                    byte[] dataIni3 = [GET_HPARS, 0x04, 0x48, 0x50, 0x30, 0x35]; //Get FW Version
                    Sending(dataIni3);
                    break;
                case MEASURE_IMPEDANCE:
                    //Process impedance value
                    ushort zraw = (ushort)((bResponse[4] << 8) + bResponse[3]);
                    currentZ = Convert.ToDouble(zraw);

                    //Write impedance to UI
                    Debug.WriteLine("Impedance received: " + currentZ);
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Impedance Received"));
                    labelZ.BeginInvoke((Action)(() => labelZ.Text = "" + currentZ));

                    //Set impedance button to not be grey anymore
                    getImp.BeginInvoke((Action)(() => getImp.Enabled = true));

                    //Send command to set max amplitude back to 5mA
                    byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x33, 50, 0x00];
                    Debug.WriteLine("TX Set Max Amp");
                    Sending(data);

                    break;
                case READ_IPG_LOG:
                    if (!_logDownloadInProgress) break;
                    int ipgPayloadLen = bResponse[1];
                    if (ipgPayloadLen <= 1) // empty or just status byte = no more entries
                    {
                        var downloadedCount = _ipgLogEntries.Count;
                        _logDownloadInProgress = false;
                        labelTX.BeginInvoke((Action)(() => labelTX.Text = "Log download"));
                        Debug.WriteLine($"--- IPG Log Download Complete ({downloadedCount} entries) ---");
                        _ipgLogEntries.Clear();
                        if (_eraseAfterDownload)
                        {
                            labelRX.BeginInvoke((Action)(() =>
                                labelRX.Text = downloadedCount == 0
                                    ? "Download complete. Erasing device log..."
                                    : $"Downloaded {downloadedCount} entries. Erasing device log..."));
                            // Erase device log now that we have a local copy
                            _logEraseInProgress = true;
                            Debug.WriteLine("--- IPG Log Erase Sent ---");
                            byte[] eraseCmd = [ERASE_IPG_LOG, 0x00];
                            Sending(eraseCmd);
                            // _pendingDisconnect is handled in ERASE_IPG_LOG case
                        }
                        else
                        {
                            SetIpgCommunicationLocked(false);
                            var completeMessage = downloadedCount == 0
                                ? "Log download complete (no entries)."
                                : $"Log download complete ({downloadedCount} entries).";
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = completeMessage));
                            if (_pendingDisconnect)
                            {
                                _pendingDisconnect = false;
                                DoDisconnect();
                            }
                        }
                    }
                    else
                    {
                        // ASCII entry at bResponse[3]; length = ipgPayloadLen - 1 (skip status byte at [2])
                        string ipgEntry = Encoding.ASCII.GetString(bResponse, 3, ipgPayloadLen - 1);
                        Debug.WriteLine("[IPG] " + ipgEntry.TrimEnd('\r', '\n')); // print immediately
                        _ipgLogEntries.Add(ipgEntry);
                        UpdateLogDownloadProgress();
                        byte[] nextReq = new byte[9];
                        nextReq[0] = READ_IPG_LOG;
                        nextReq[1] = 0x07;
                        Array.Copy(ParseIpgTimestamp(ipgEntry), 0, nextReq, 2, 7);
                        Sending(nextReq);
                    }
                    break;
                case ERASE_IPG_LOG:
                    _logEraseInProgress = false;
                    SetIpgCommunicationLocked(false);
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Log erase complete."));
                    Debug.WriteLine("--- IPG Log Erase Complete ---");
                    if (_pendingDisconnect)
                    {
                        _pendingDisconnect = false;
                        DoDisconnect();
                    }
                    break;
                case SET_RTC:
                    Debug.WriteLine("--- IPG RTC Set Complete ---");
                    break;
                case SHUTDOWN_SYSTEM:
                    Debug.WriteLine("RX Shutdown");
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "IPG Shut Down"));
                    DoDisconnect(); // bypass FormClosing so no log download is attempted
                    break;
                case ACC_START:
                    if (bResponse[2] == 0) //Status OK
                    {
                        Debug.WriteLine("XLR Status ok");
                        XLtimer.Elapsed += XLtimer_Elapsed;
                        XLtimer.AutoReset = true;
                        XLtimer.Interval = 250; // ms — poll at ~4 Hz for responsive display
                        XLtimer.Enabled = true;
                        _xlrHead = 0; _xlrCount = 0; // reset rolling buffer on new session
                        if (bResponse[3] == AddrGtSp[0])
                        {
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = "Started XL-G"));
                            Debug.WriteLine("RX Started XL-G");
                        }
                        else if (bResponse[3] == AddrGtSp[1])
                        {
                            labelRX.BeginInvoke((Action)(() => labelRX.Text = "Started XL-V"));
                            Debug.WriteLine("RX Started XL-V");
                        }
                    }
                    else //Status not OK
                    {
                        Debug.WriteLine("XLR Status Not Ok: " + bResponse[2]);
                        bView.BeginInvoke((Action)(() => bView.Text = "Stop Viewing"));
                        Application.DoEvents();
                        bView.BeginInvoke((Action)(() => bView.PerformClick()));
                        if (bResponse[2] == 2) { Debug.WriteLine("Start Comm Error"); }
                        else { Debug.WriteLine("Start Error: " + bResponse[2].ToString()); }
                    }
                    break;
                case ACC_GET:
                    if ((bResponse[2] == 0) && (bResponse.Length >= 72)) // data is present
                    {
                        int dLength = (bResponse.Length - 12) / 6 / DecFactor; // 12 = header + CRC16
                        int CurX = 0;

                        if (bXLFirst)
                        { StartX = (int)(0.01 * BitConverter.ToUInt32(bResponse, 4)); bXLFirst = false; }
                        else
                        { CurX = (int)(0.01 * BitConverter.ToUInt32(bResponse, 4)) - StartX; }

                        if (dLength <= 0) break;

                        double[] RAWdata = new double[dLength * DecFactor];
                        double[] Xdata = new double[dLength];
                        double[] Ydata = new double[dLength];

                        for (int i = 0; i < dLength * DecFactor; i++)
                        {
                            RAWdata[i] = Math.Sqrt(
                                Math.Pow(Convert.ToDouble((unchecked((short)((bResponse[i * 6 + 11] << 8) + bResponse[i * 6 + 10])) >> 6)), 2) +
                                Math.Pow(Convert.ToDouble((unchecked((short)((bResponse[i * 6 + 13] << 8) + bResponse[i * 6 + 12])) >> 6)), 2) +
                                Math.Pow(Convert.ToDouble((unchecked((short)((bResponse[i * 6 + 15] << 8) + bResponse[i * 6 + 14])) >> 6)), 2));
                        }

                        for (int di = 0; di < dLength; di++)
                        {
                            Xdata[di] = 0.1 * (CurX + dIncX10 * di); // deciseconds → seconds
                            Ydata[di] = RAWdata.Skip(DecFactor * di).Take(DecFactor).ToArray().Average();
                        }

                        // Append new samples to rolling ring buffer
                        for (int j = 0; j < dLength; j++)
                        {
                            _xlrTimes[_xlrHead] = Xdata[j];
                            _xlrMags[_xlrHead] = Ydata[j];
                            _xlrHead = (_xlrHead + 1) % XlrBufSize;
                            if (_xlrCount < XlrBufSize) _xlrCount++;
                        }

                        // Linearize ring buffer into contiguous snapshot arrays
                        int snapCount = _xlrCount;
                        double[] snapT = new double[snapCount];
                        double[] snapM = new double[snapCount];
                        int snapStart = _xlrCount < XlrBufSize ? 0 : _xlrHead;
                        for (int k = 0; k < snapCount; k++)
                        {
                            int idx = (snapStart + k) % XlrBufSize;
                            snapT[k] = _xlrTimes[idx];
                            snapM[k] = _xlrMags[idx];
                        }

                        // Single Clear + redraw from rolling buffer — eliminates overlap
                        formsPlot1.BeginInvoke((Action)(() =>
                        {
                            formsPlot1.Plot.Clear();
                            formsPlot1.Plot.Add.SignalXY(snapT, snapM, Colors.Red);
                            formsPlot1.Plot.Axes.AutoScale();
                            formsPlot1.Refresh();
                        }));

                        labelV.BeginInvoke((Action)(() => labelV.Text = snapCount.ToString()));
                        labelRX.BeginInvoke((Action)(() => labelRX.Text = "Data+"));

                        lock (csvLock)
                        {
                            if (isSaving && csvWriter != null)
                            {
                                csvWriter.WriteLine((XLN + 1) + "," + packetTs + "," + dLength + "," +
                                                    string.Join(",", Ydata.Select(b => b.ToString("F3"))));
                                csvWriter.Flush();
                            }
                        }
                    }
                    else // bad status or no data
                    {
                        if (bResponse[2] == 1) { Debug.WriteLine("Buffer overflow"); }
                        else if (bResponse[2] == 2) { Debug.WriteLine("Comm Error"); }
                        else { Debug.WriteLine("Bad data: " + (bResponse.Length - 12) + " < " + (bResponse[1] - 7)); }
                    }
                    break;
                case ACC_STOP:
                    labelRX.BeginInvoke((Action)(() => labelRX.Text = "Stopped XL"));
                    Debug.WriteLine("RX Stopped XL");
                    break;
                default:
                    break;
            }
        }
        public async void SendToRemote(byte[] data)
        {
            if (rxCharacteristic != null)
            {
                try
                {
                    var writer = new DataWriter();
                    writer.WriteBytes(data);
                    var status = await rxCharacteristic.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithoutResponse);
                    if (status != GattCommunicationStatus.Success)
                    {
                        Debug.WriteLine($"TX failed: {status}");
                        // Retry once
                        await Task.Delay(100);
                        status = await rxCharacteristic.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithoutResponse);
                        Debug.WriteLine($"TX retry status: {status}");

                        if (status != GattCommunicationStatus.Success)
                            DoDisconnect();   // or attempt reconnect?
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SendToRemote Error {ex.Message}"); DoDisconnect();
                }
            }
        }
        public void QueueSendToRemote(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            _txChannel.Writer.TryWrite(data);  // returns false only if completed
        }
        private async Task TxLoopAsync(CancellationToken ct)
        {
            try
            {
                while (await _txChannel.Reader.WaitToReadAsync(ct))
                {
                    while (_txChannel.Reader.TryRead(out var payload))
                    {
                        if (ct.IsCancellationRequested) return;

                        // If disconnected/invalidated, you can optionally drop or buffer
                        var ch = rxCharacteristic;
                        if (ch == null)
                            continue;

                        var status = await WriteOnceWithRetryAsync(ch, payload, ct);

                        if (status != GattCommunicationStatus.Success)
                        {
                            Debug.WriteLine($"TX permanently failed: {status}");

                            // For "Unreachable", treat as likely disconnect
                            if (status == GattCommunicationStatus.Unreachable)
                            {
                                // IMPORTANT: don't call Application.Exit()
                                // Prefer: trigger your disconnect/reconnect workflow
                                DoDisconnect();
                                return;
                            }

                            // For other statuses, either keep going or disconnect based on your preference
                            // DoDisconnect();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { Debug.WriteLine("Shutting down"); }
        }
        private static async Task<GattCommunicationStatus> WriteOnceWithRetryAsync(
            GattCharacteristic ch,
            byte[] payload,
            CancellationToken ct)
        {
            // 1st attempt
            var status = await WriteAsync(ch, payload, ct);
            if (status == GattCommunicationStatus.Success)
                return status;

            Debug.WriteLine($"TX failed: {status}");

            // Retry once (or twice) with backoff
            await Task.Delay(100, ct);
            status = await WriteAsync(ch, payload, ct);
            Debug.WriteLine($"TX retry status: {status}");

            return status;
        }

        private static async Task<GattCommunicationStatus> WriteAsync(
            GattCharacteristic ch,
            byte[] payload,
            CancellationToken ct)
        {
            // DataWriter per call (cheap enough, avoids state issues)
            var writer = new DataWriter();
            writer.WriteBytes(payload);
            var buffer = writer.DetachBuffer();

            // ct can't be passed directly to WriteValueAsync, but we can at least honor it before/after
            if (ct.IsCancellationRequested) return GattCommunicationStatus.Unreachable;

            return await ch.WriteValueAsync(buffer, GattWriteOption.WriteWithoutResponse);
        }


        public async void DoDisconnect()
        {
            if (_disconnecting) return;
            _disconnecting = true;
            Debug.WriteLine("Disconnecting.");

            BLEtimer?.Stop();

            await StopTxLoopAsync();    //Stops write queue (I think)

            if (txCharacteristic != null)
            {
                txCharacteristic.ValueChanged -= SendFromRemote;
            }

            //Unpair BLE device
            if (BLEDevice != null)
            {
                try
                {
                    if (BLEDevice.DeviceInformation.Pairing.IsPaired)
                    {
                        DeviceUnpairingResult dupr = await BLEDevice.DeviceInformation.Pairing.UnpairAsync();
                        while (dupr.Status != DeviceUnpairingResultStatus.Unpaired)
                        { Application.DoEvents(); }
                        Debug.WriteLine("Unpaired BLE");
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error during unpairing: {ex.Message}");
                }
                bleWorkerCts?.Cancel();
                nusService?.Dispose();
                nusService = null;
                txCharacteristic = null;
                rxCharacteristic = null;
                BLEDevice?.Dispose();
                BLEDevice = null;
            }

            //Close COM port
            if (port != null && port.IsOpen)
            {
                port.Close();
                port.Dispose();
                Debug.WriteLine("Closed COM ports");
            }

            if (_selectionForm != null)
            {
                _selectionForm.BeginInvoke((Action)(() =>
                {
                    _selectionForm.StartScanning();
                    _selectionForm.Show();
                }));
            }
            if (!IsDisposed && IsHandleCreated)
                this.BeginInvoke((Action)(() => this.Close()));
        }
        private void Form1_Load(object sender, EventArgs e)
        {
            Directory.SetCurrentDirectory(currentDir);
            formsPlot1.Plot.Axes.SetLimitsX(0, (int)((10000 / DecValue - 9) * DECPeriod)); //msec
            //formsPlot1.Plot.Axes.SetLimitsX(0, FFTsize); //Hz
            formsPlot1.Plot.Axes.SetLimitsY(-40, 40);

            if (useBluetooth)
            {
                _ = ConnectAsync();
            }
            else
            {
                //Serial port for USB connection - use the port the IPG answers on
                var (portName, probeMsg) = ProbeUsbPorts();
                Debug.WriteLine("USB probe: " + probeMsg);
                if (portName != null)
                {
                    port = new SerialPort(portName, UsbBaudRate, Parity.None, 8, StopBits.One);
                    port.DataReceived += OnUSBRX;
                    port.Open();
                    Debug.WriteLine("Serial port open: " + port.ToString());
                    Debug.WriteLine("TX Admin Mode");
                    labelTX.Text = "Admin Mode";
                    labelRX.Text = "";
                    byte[] authPayload = BuildAuthData(currentDir + private_key_path);
                    Sending(authPayload);
                    //Sending(AuthData); //dataIni1

                    StartWorkers();
                    Debug.WriteLine("Started workers");
                }
                else { Debug.WriteLine("No serial ports found!"); DoDisconnect(); }
            }
        }
        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            Debug.WriteLine("Closing Form");
            if (BLEDevice != null && AutoLogEnabled)
            {
                e.Cancel = true;
                _pendingDisconnect = true;
                StartLogDownload();  // no-op if already in progress; erase case handles final DoDisconnect
            }
            else
            {
                DoDisconnect();
            }
        }

        private void txtFname_TextChanged(object sender, EventArgs e)
        {

        }
        private void SendUSB(byte[] data)
        {
            // No DiscardInBuffer here: it would drop reply bytes not yet read by OnUSBRX
            port.Write(data, 0, data.Length);
            Debug.WriteLine("USB TX: " + BitConverter.ToString(data));
        }

        private void OnUSBRX(object sender, SerialDataReceivedEventArgs e)
        {
            try
            {
                //New USB code with buffer
                int count = port.BytesToRead;
                byte[] incoming = new byte[count];
                port.Read(incoming, 0, count);

                Debug.WriteLine("USB RX: " + BitConverter.ToString(incoming));

                lock (usbRxBuffer)
                {
                    usbRxBuffer.AddRange(incoming);
                    Debug.WriteLine("USB Buffer: " + System.String.Join("-", usbRxBuffer));

                    while (true)
                    {
                        Debug.WriteLine("USB Buffer: " + System.String.Join("-", usbRxBuffer));

                        //Check if buffer is too short -> return and wait for more data
                        if (usbRxBuffer.Count < 4)
                        {
                            Debug.WriteLine("Buffer too short: " + usbRxBuffer.Count + " bits.");
                            return;
                        }

                        byte opcode = usbRxBuffer[0];
                        int payloadLen = usbRxBuffer[1];
                        int expectedPacketLen = 1 + 2 + payloadLen + 2;

                        //check if first byte is zero -> remove first byte and try again
                        if (usbRxBuffer[0] == 0x00)
                        {
                            Debug.WriteLine("First bit null.");
                            usbRxBuffer.RemoveAt(0);
                            continue;
                        }

                        //Check if first byte is not an opcode -> remove first byte and try again
                        if (!ValidOpcode(opcode))
                        {
                            Debug.WriteLine("Not a valid opcode.");
                            usbRxBuffer.RemoveAt(0);
                            continue;
                        }

                        //Check if buffer too large -> remove first byte and try again
                        if (usbRxBuffer.Count > 201)
                        {
                            Debug.WriteLine("Buffer too large.");
                            usbRxBuffer.RemoveAt(0);
                            continue;
                        }

                        //Check if packet length matches -> return and wait for more data
                        if (usbRxBuffer.Count < expectedPacketLen)
                        {
                            Debug.WriteLine("Received data too short.Expected: " + expectedPacketLen + " Counted: " + usbRxBuffer.Count);
                            return;
                        }

                        byte[] packet = usbRxBuffer.GetRange(0, expectedPacketLen).ToArray();

                        /*
                        //Check CRC is valid -> return and wait for more data (or flush and wait for another command? Maybe do this by removing first bit and cycling through?)
                        if (!ValidateCRC(packet))
                        {
                            Debug.WriteLine("USB RX CRC ERROR");
                            usbRxBuffer.RemoveAt(0);
                            continue;
                        }
                        */

                        usbRxBuffer.RemoveRange(0, expectedPacketLen);
                        dataQueue.Enqueue((packet, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                        dataEvent.Set();
                        bReceived = true; // keep-alive for BLEtimer
                        if (packet[0] == _usbAwaitOpcode) _usbReplyEvent.Set();

                        Debug.WriteLine("USB RX sent to dataQueue: " + BitConverter.ToString(packet));
                    }
                }
            }
            catch (Exception ex)
            { Console.WriteLine($"Error in async data reception: {ex.Message}"); }
        }

        //Does not work with extra 0x00 in received packets
        //TODO need to fix
        private bool ValidateCRC(byte[] packet)
        {
            if (packet == null || packet.Length < 4)
            {
                Debug.WriteLine("CRC Check - Packet too short");
                return false; // too small to contain opcode,len,crc
            }

            int payloadLen = packet[1];
            int expectedLength = 1 + 1 + payloadLen + 2;

            if (packet.Length != expectedLength)
            {
                Debug.WriteLine("CRC Check - Packet Wrong Length");
                return false; // malformed or truncated
            }

            // Compute CRC over all bytes except last two
            const ushort polynomial = 0x1021;
            ushort crc = 0xFFFF;

            for (int i = 0; i < packet.Length - 2; i++)
            {
                crc ^= (ushort)(packet[i] << 8);

                for (int bit = 0; bit < 8; bit++)
                {
                    if ((crc & 0x8000) != 0)
                        crc = (ushort)((crc << 1) ^ polynomial);
                    else
                        crc <<= 1;
                }
            }

            // Extract CRC from packet (little-endian)
            ushort crcPacket = (ushort)(packet[packet.Length - 2] |
                                       (packet[packet.Length - 1] << 8));

            return crc == crcPacket;
        }

        private bool ValidOpcode(byte op)
        {
            return op == AUTH ||
                op == GET_HPARS ||
                op == SET_SPARS ||
                op == START_MANUAL_THERAPY ||
                op == STOP_MANUAL_THERAPY ||
                op == GET_SENSOR ||
                op == GET_SPARS ||
                op == SET_BLEPARS ||
                op == READ_IPG_LOG ||
                op == ERASE_IPG_LOG ||
                op == SET_RTC ||
                op == GET_RTC ||
                op == SHUTDOWN_SYSTEM ||
                op == GET_BLEPARS ||
                op == MEASURE_IMPEDANCE ||
                op == ACC_START ||
                op == ACC_GET ||
                op == ACC_STOP;
        }

        private void SetIpgRtc()
        {
            DateTime utc = DateTime.UtcNow;
            Debug.WriteLine($"--- Setting IPG RTC to {utc:yyyy-MM-dd HH:mm:ss} UTC ---");
            byte[] data = new byte[8];
            data[0] = SET_RTC;
            data[1] = 0x06;                      // 6-byte payload
            data[2] = (byte)(utc.Year - 2000);   // 2-digit year
            data[3] = (byte)utc.Month;
            data[4] = (byte)utc.Day;
            data[5] = (byte)utc.Hour;
            data[6] = (byte)utc.Minute;
            data[7] = (byte)utc.Second;
            Sending(data);
        }

        private bool _eraseAfterDownload = false;

        private IEnumerable<Control> GetIpgCommunicationControls()
        {
            yield return bGet;
            yield return bSendPA;
            yield return bGetPA;
            yield return bSendPW;
            yield return bGetPW;
            yield return bSendPF;
            yield return bGetPF;
            yield return bSendPR;
            yield return bGetPR;
            yield return bSendTN;
            yield return bGetTN;
            yield return bSendTF;
            yield return bGetTF;
            yield return bSendC1;
            yield return bGetC1;
            yield return bSendC2;
            yield return bGetC2;
            yield return bStimOn;
            yield return getImp;
            yield return ckVNB;
            yield return groupSignalMode;
            yield return groupSineWave;
            yield return bSendV1;
            yield return bGetV1;
            yield return bSendV2;
            yield return bGetV2;
            yield return bSendVamp;
            yield return bGetVamp;
            yield return bSendVfreq;
            yield return bGetVfreq;
            yield return bSendVon;
            yield return bGetVon;
            yield return bSendVoff;
            yield return bGetVoff;
            yield return bSetMaxBlock;
            yield return bStimMax;
            yield return bZmin;
            yield return bBlockMax;
            yield return bDownloadLogs;
            yield return bClearLogs;
            yield return Shutdown;
            yield return bTestUSB;
        }

        private void SetIpgCommunicationLocked(bool locked)
        {
            void Apply()
            {
                if (locked)
                {
                    _savedControlEnabled.Clear();
                    foreach (var control in GetIpgCommunicationControls())
                    {
                        _savedControlEnabled[control] = control.Enabled;
                        control.Enabled = false;
                    }
                }
                else if (_savedControlEnabled.Count > 0)
                {
                    foreach (var entry in _savedControlEnabled)
                    {
                        entry.Key.Enabled = entry.Value;
                    }

                    _savedControlEnabled.Clear();
                }
            }

            if (InvokeRequired)
            {
                BeginInvoke((Action)Apply);
            }
            else
            {
                Apply();
            }
        }

        private void UpdateLogDownloadProgress()
        {
            var count = _ipgLogEntries.Count;
            var message = count == 0
                ? "Downloading logs..."
                : $"Downloading logs... ({count} entries)";

            void Apply()
            {
                labelTX.Text = "Downloading logs";
                labelRX.Text = message;
            }

            if (labelRX.InvokeRequired)
            {
                labelRX.BeginInvoke((Action)Apply);
            }
            else
            {
                Apply();
            }
        }

        private void StartLogDownload(bool eraseAfter = true)
        {
            if (_logDownloadInProgress) return;
            _logDownloadInProgress = true;
            _eraseAfterDownload = eraseAfter;
            _ipgLogEntries.Clear();
            SetIpgCommunicationLocked(true);
            UpdateLogDownloadProgress();
            Debug.WriteLine("--- IPG Log Download Start ---");
            byte[] data = new byte[9];
            data[0] = READ_IPG_LOG;
            data[1] = 0x07; // 7-byte timestamp payload, all zeros = before all entries
            Sending(data);
        }

        private static byte[] ParseIpgTimestamp(string entry)
        {
            // Format: [20YY-MM-DDThh:mm:ssZ(uuu)]
            return new byte[]
            {
                byte.Parse(entry.Substring(3, 2)),   // YY
                byte.Parse(entry.Substring(6, 2)),   // MM
                byte.Parse(entry.Substring(9, 2)),   // DD
                byte.Parse(entry.Substring(12, 2)),  // hh
                byte.Parse(entry.Substring(15, 2)),  // mm
                byte.Parse(entry.Substring(18, 2)),  // ss
                byte.Parse(entry.Substring(22, 3)),  // uuu
            };
        }

        private void rbSignalMode_CheckedChange(object sender, EventArgs e)
        {
            if (!(sender is RadioButton rb) || !rb.Checked) return;

            if (rb == rbEMG1) CurrentSignalMode = SignalMode.ECGH;
            else if (rb == rbEMG2) CurrentSignalMode = SignalMode.ECGR;
            else if (rb == rbEMG3) CurrentSignalMode = SignalMode.EMG1;
            else if (rb == rbEMG4) CurrentSignalMode = SignalMode.EMG2;
            else if (rb == rbXLR) CurrentSignalMode = SignalMode.XL;

            if (CurrentSignalMode != SignalMode.XL)
                ResetSignalState();

            Debug.WriteLine($"Signal mode changed to {CurrentSignalMode}");
        }

        private void ApplySignalConfig()
        {
            if (!SignalConfigs.TryGetValue(CurrentSignalMode, out var cfg)) return;
            sampleRate = cfg.SampleRate;
            DecValue = cfg.DecValue;
            FFTsize = cfg.FFTsize;
            inMaxValue = cfg.InMaxValue;
            outMaxValue = cfg.OutMaxValue;
            PlotLen = cfg.PlotSeconds;
            DECPeriod = (int)(1000.0 * cfg.DecValue / cfg.SampleRate);
        }

        private void ResetSignalState()
        {
            ApplySignalConfig();
            if (!SignalConfigs.TryGetValue(CurrentSignalMode, out var cfg)) return;

            double displayHz = cfg.SampleRate / (double)cfg.DecValue;
            int bufSize = (int)(cfg.PlotSeconds * displayHz);
            _rollBuf = new double[bufSize];
            _rollHead = 0;
            _rollCount = 0;
            _dcEstimate = 0.0;

            double fs = cfg.SampleRate;

            // HP filter (Butterworth 2nd-order high-pass)
            {
                double w = 2 * Math.PI * cfg.HpHz / fs, cw = Math.Cos(w), sw = Math.Sin(w), al = sw / (2 * 0.7071), a0 = 1 + al;
                _hpFilter.Reset((1 + cw) / 2 / a0, -(1 + cw) / a0, (1 + cw) / 2 / a0, -2 * cw / a0, (1 - al) / a0);
            }

            // LP filter (Butterworth 2nd-order low-pass)
            {
                double w = 2 * Math.PI * cfg.LpHz / fs, cw = Math.Cos(w), sw = Math.Sin(w), al = sw / (2 * 0.7071), a0 = 1 + al;
                _lpFilter.Reset((1 - cw) / 2 / a0, (1 - cw) / a0, (1 - cw) / 2 / a0, -2 * cw / a0, (1 - al) / a0);
            }

            // Notch filter, or identity pass-through if NotchHz==0
            if (cfg.NotchHz > 0)
            {
                double w = 2 * Math.PI * cfg.NotchHz / fs, cw = Math.Cos(w), sw = Math.Sin(w), al = sw / (2 * cfg.NotchQ), a0 = 1 + al;
                _notchFilter.Reset(1 / a0, -2 * cw / a0, 1 / a0, -2 * cw / a0, (1 - al) / a0);
            }
            else
            { _notchFilter.Reset(1, 0, 0, 0, 0); }

            Debug.WriteLine($"ResetSignalState: mode={CurrentSignalMode} bufSize={bufSize} fs={cfg.SampleRate} dec={cfg.DecValue}");
        }


        // -------- Rolling display helpers --------
        private double[] LinearizeRingBuffer()
        {
            int count = _rollCount;
            double[] snap = new double[count];
            if (count == 0) return snap;

            if (count < _rollBuf.Length)
            {
                Array.Copy(_rollBuf, 0, snap, 0, count);
            }
            else
            {
                // Buffer is full and wrapping: oldest sample sits at _rollHead
                int fromHead = _rollBuf.Length - _rollHead;
                Array.Copy(_rollBuf, _rollHead, snap, 0, fromHead);
                Array.Copy(_rollBuf, 0, snap, fromHead, _rollHead);
            }
            return snap;
        }

        private void UpdateRollingDisplay(int curPacket)
        {
            if (_rollBuf == null) return;
            if (!SignalConfigs.TryGetValue(CurrentSignalMode, out var cfg)) return;

            // Extract the 100 raw samples for this packet
            double[] packet = new double[PacketLen];
            Array.Copy(EMGdata, curPacket * PacketLen, packet, 0, PacketLen);

            // DC removal via exponential moving average (helps HP filter warm up)
            for (int i = 0; i < packet.Length; i++)
            {
                _dcEstimate += DcAlpha * (packet[i] - _dcEstimate);
                packet[i] -= _dcEstimate;
            }

            // Incremental IIR filtering — state persists across packets
            packet = _hpFilter.Process(packet);
            packet = _lpFilter.Process(packet);
            packet = _notchFilter.Process(packet); // identity pass-through if NotchHz==0

            // Decimate and write into ring buffer (DecValue must divide PacketLen)
            int samplesOut = PacketLen / cfg.DecValue;
            for (int j = 0; j < samplesOut; j++)
            {
                _rollBuf[_rollHead] = packet[j * cfg.DecValue];
                _rollHead = (_rollHead + 1) % _rollBuf.Length;
                if (_rollCount < _rollBuf.Length) _rollCount++;
            }

            // Snapshot on the worker thread before crossing to the UI thread
            double[] plotSnap = LinearizeRingBuffer();
            double dtPlot = cfg.DecValue / (double)cfg.SampleRate;

            formsPlot1.BeginInvoke((Action)(() =>
            {
                formsPlot1.Plot.Clear();
                formsPlot1.Plot.Add.Signal(plotSnap, dtPlot);
                formsPlot1.Plot.XLabel("Time (s)");
                formsPlot1.Plot.YLabel("Signal (a.u.)");
                formsPlot1.Plot.Axes.SetLimitsX(0, cfg.PlotSeconds);
                formsPlot1.Plot.Axes.AutoScaleY();
                formsPlot1.Refresh();
            }));
        }

        //Helper functions
        private double[] DownsampleByPicking(double[] x, int dec)
        {
            int n = (x.Length + dec - 1) / dec;
            double[] y = new double[n];
            int j = 0;
            for (int i = 0; i < x.Length; i += dec)
                y[j++] = x[i];
            return y;
        }

        private double[] ApplyLowPassBiquad(double[] x, double fs, double fc, double q = 0.7071)
        {
            double w0 = 2 * Math.PI * fc / fs;
            double cosw0 = Math.Cos(w0);
            double sinw0 = Math.Sin(w0);
            double alpha = sinw0 / (2 * q);

            double b0 = (1 - cosw0) / 2;
            double b1 = 1 - cosw0;
            double b2 = (1 - cosw0) / 2;
            double a0 = 1 + alpha;
            double a1 = -2 * cosw0;
            double a2 = 1 - alpha;

            return ApplyBiquad(x, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
        }

        private double[] ApplyHighPassBiquad(double[] x, double fs, double fc, double q = 0.7071)
        {
            double w0 = 2 * Math.PI * fc / fs;
            double cosw0 = Math.Cos(w0);
            double sinw0 = Math.Sin(w0);
            double alpha = sinw0 / (2 * q);

            double b0 = (1 + cosw0) / 2;
            double b1 = -(1 + cosw0);
            double b2 = (1 + cosw0) / 2;
            double a0 = 1 + alpha;
            double a1 = -2 * cosw0;
            double a2 = 1 - alpha;

            return ApplyBiquad(x, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
        }

        private double[] ApplyNotchBiquad(double[] x, double fs, double f0, double q = 30.0)
        {
            double w0 = 2 * Math.PI * f0 / fs;
            double cosw0 = Math.Cos(w0);
            double sinw0 = Math.Sin(w0);
            double alpha = sinw0 / (2 * q);

            double b0 = 1;
            double b1 = -2 * cosw0;
            double b2 = 1;
            double a0 = 1 + alpha;
            double a1 = -2 * cosw0;
            double a2 = 1 - alpha;

            return ApplyBiquad(x, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
        }

        private double[] ApplyBiquad(double[] x, double b0, double b1, double b2, double a1, double a2)
        {
            double[] y = new double[x.Length];
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;

            for (int n = 0; n < x.Length; n++)
            {
                double x0 = x[n];
                double y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;

                y[n] = y0;

                x2 = x1; x1 = x0;
                y2 = y1; y1 = y0;
            }
            return y;
        }

        private void getImp_Click(object sender, EventArgs e)
        {
            //From Victor: need to set max safe amplitude to 0.5mA, then get impedance, then change back to 5mA

            //Set button to be greyed out
            getImp.Enabled = false;

            //Set "measuring impedance" flag to True
            PMode = 3;

            //Send command to change max safe amplitude to 0.5mA
            byte st = (byte)(Convert.ToDecimal(0.5 * 10));  //Max safe amp of 0.5, multiply by 10 when sending byte
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x33, st, 0x00];
            Debug.WriteLine("TX Set Max Amp");
            Sending(data);

            //In received area, need to receive it and if impedance flag is true then get impedance:
            //Once received impedance, then send command to set back to 5mA and change flag to false
        }

        private void bGetVamp_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x35];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtVAmp.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bGetVfreq_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x37];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtVfreq.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bGetVon_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x38];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtVon.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bGetVoff_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x39];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtVoff.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bGetV1_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x31];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtV1.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bGetV2_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x32];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtV2.Text = "";
            PMode = 0;
            Sending(data);
        }

        private void bSendV1_Click(object sender, EventArgs e)  //Nerve block cathod
        {
            if (!StimInputValidation.TryParseInt(txtV1, "Cathode", 1, 4, out var cathode, ReportParameterError))
            {
                return;
            }

            byte st = (byte)cathode;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x31, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bSendV2_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtV2, "Anode", 2, 5, out var anode, ReportParameterError))
            {
                return;
            }

            byte st = (byte)anode;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x32, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bSendVamp_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseDecimal(txtVAmp, "Sine amplitude", 0m, 4m, out var sineAmp, ReportParameterError))
            {
                return;
            }

            byte st = (byte)(sineAmp * 10);
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x35, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bSendVfreq_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtVfreq, "Sine frequency", 1, 15, out var sineHz, ReportParameterError))
            {
                return;
            }

            int sineFreq = sineHz * 10;
            byte st1 = (byte)(sineFreq % 256);
            byte st2 = (byte)(sineFreq / 256);
            //byte[] data = [SET_SPARS, 0x06, 0x53, 0x54, 0x33, 0x31, st1, st2];
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x37, st1, st2];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bSendVon_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtVon, "On time", 10, 300, out var onTime, ReportParameterError))
            {
                return;
            }

            byte st = (byte)onTime;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x38, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bSendVoff_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtVoff, "Off time", 0, 300, out var offTime, ReportParameterError))
            {
                return;
            }

            byte st = (byte)offTime;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x39, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bStimMax_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x33];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bZmin_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x34];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void bBlockMax_Click(object sender, EventArgs e)
        {
            byte[] data = [GET_SPARS, 0x04, 0x53, 0x50, 0x31, 0x36];
            Debug.WriteLine("TX Get Params");
            labelTX.Text = "Get Params";
            labelRX.Text = "";
            txtMaxVNB.Text = "";
            Sending(data);
        }

        private void bSetMaxBlock_Click(object sender, EventArgs e)
        {
            if (!StimInputValidation.TryParseInt(txtMaxVNB, "Max VNB", 0, 255, out var maxVnb, ReportParameterError))
            {
                return;
            }

            byte st = (byte)maxVnb;
            byte[] data = [SET_SPARS, 0x06, 0x53, 0x50, 0x31, 0x36, st, 0x00];
            labelTX.Text = "Set Params";
            labelRX.Text = "";
            Sending(data);
        }

        private void ckVNB_CheckedChanged(object sender, EventArgs e)
        {
            if (ckVNB.Checked)
            {
                useVNBlock = true;
                groupSineWave.Enabled = true;
                txtC1.Enabled = false;
                bSendC1.Enabled = false;
                bGetC1.Enabled = false;
                label8.Enabled = false;
                txtC2.Enabled = false;
                bSendC2.Enabled = false;
                bGetC2.Enabled = false;
                label9.Enabled = false;
            }
            else
            {
                useVNBlock = false;
                groupSineWave.Enabled = false;
                txtC1.Enabled = true;
                bSendC1.Enabled = true;
                bGetC1.Enabled = true;
                label8.Enabled = true;
                txtC2.Enabled = true;
                bSendC2.Enabled = true;
                bGetC2.Enabled = true;
                label9.Enabled = true;
            }
        }

        private byte[] BuildAuthData(string privateKeyPath)
        {
            // 1) Message plus random number
            Random rnd = new Random();
            string msg = "OpenAVNS ADMIN AUTH v1" + rnd.Next().ToString();
            byte[] msgBytes = System.Text.Encoding.UTF8.GetBytes(msg);

            // 2) Hash it
            byte[] hash = CryptoAuth.Sha256(msgBytes);

            // 3) Load private key scalar d (32 bytes)
            byte[] priv = CryptoAuth.LoadPrivateKey32FromHexFile(privateKeyPath); // your file loader

            // 4) Create signature (r,s)
            (byte[] r, byte[] s) = CryptoAuth.SignHashP256_RawRs(hash, priv);

            // 5) Payload = r||s||hash
            return BuildAuthCode(r, s, hash);
        }

        private static byte[] BuildAuthCode(byte[] r, byte[] s, byte[] hash)
        {
            if (r.Length != 32 || s.Length != 32 || hash.Length != 32)
                throw new ArgumentException("r, s, hash must all be 32 bytes.");

            byte[] opCode = [AUTH];
            byte[] pLength = [0x6A];
            byte[] linkedFW = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
            byte[] linkedBLE = [0x00, 0x00, 0x00, 0x00];

            byte[] payload = new byte[108];
            System.Buffer.BlockCopy(opCode, 0, payload, 0, 1);   //Op code: 0xF0
            System.Buffer.BlockCopy(pLength, 0, payload, 1, 1);   //Payload length (106)
            System.Buffer.BlockCopy(r, 0, payload, 2, 32);  //r parameter
            System.Buffer.BlockCopy(s, 0, payload, 34, 32); //s parameter
            System.Buffer.BlockCopy(hash, 0, payload, 66, 32);  //hash
            System.Buffer.BlockCopy(linkedFW, 0, payload, 98, 6);  //6 bytes linked FW version (all zeroes for now)
            System.Buffer.BlockCopy(linkedBLE, 0, payload, 104, 4);  //4 bytes linked BLE ID (all zeroes for now)

            return payload;
        }

        // -------- Per-mode configuration --------

        private struct SignalModeConfig
        {
            public float SampleRate;
            public int DecValue;        // must divide PacketLen (100) evenly
            public int FFTsize;
            public int InMaxValue, OutMaxValue;
            public int PlotSeconds;     // display window width
            public double HpHz, LpHz;
            public double NotchHz, NotchQ; // NotchHz=0 → identity (no notch)
        }

        private static readonly Dictionary<SignalMode, SignalModeConfig> SignalConfigs =
            new Dictionary<SignalMode, SignalModeConfig>
            {
                [SignalMode.ECGH] = new SignalModeConfig { SampleRate = 256, DecValue = 1, FFTsize = 256, InMaxValue = 3, OutMaxValue = 4, PlotSeconds = 8, HpHz = 0.5, LpHz = 40, NotchHz = 60, NotchQ = 30 },
                [SignalMode.ECGR] = new SignalModeConfig { SampleRate = 256, DecValue = 1, FFTsize = 256, InMaxValue = 3, OutMaxValue = 4, PlotSeconds = 8, HpHz = 0.01, LpHz = 20, NotchHz = 60, NotchQ = 30 },
                [SignalMode.EMG1] = new SignalModeConfig { SampleRate = 6400, DecValue = 10, FFTsize = 256, InMaxValue = 3, OutMaxValue = 4, PlotSeconds = 2, HpHz = 20, LpHz = 500, NotchHz = 60, NotchQ = 30 },
                [SignalMode.EMG2] = new SignalModeConfig { SampleRate = 6400, DecValue = 10, FFTsize = 256, InMaxValue = 3, OutMaxValue = 4, PlotSeconds = 2, HpHz = 300, LpHz = 3000, NotchHz = 0, NotchQ = 30 },
            };

        // -------- Persistent biquad filter state --------

        private class BiquadState
        {
            public double b0, b1, b2, a1, a2;
            public double x1, x2, y1, y2;

            public void Reset(double b0, double b1, double b2, double a1, double a2)
            {
                this.b0 = b0; this.b1 = b1; this.b2 = b2;
                this.a1 = a1; this.a2 = a2;
                x1 = x2 = y1 = y2 = 0.0;
            }

            public double[] Process(double[] x)
            {
                double[] y = new double[x.Length];
                for (int n = 0; n < x.Length; n++)
                {
                    double x0 = x[n];
                    double y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                    y[n] = y0;
                    x2 = x1; x1 = x0;
                    y2 = y1; y1 = y0;
                }
                return y;
            }
        }

        private void chkDev_CheckedChanged(object sender, EventArgs e)
        {
            if (chkDev.Checked)
            {
                groupDev.Enabled = true;
                groupDev.Visible = true;
            }
            else
            {
                groupDev.Enabled = false;
                groupDev.Visible = false;
            }
        }

        private void labelV_Click(object sender, EventArgs e)
        {

        }

        private void chkSave_CheckedChanged(object sender, EventArgs e)
        {
            if (chkSave.Checked)
            {
                isSaving = true;
                label16.Enabled = true;
                txtFname.Enabled = true;
            }
            else
            {
                isSaving = false;
                label16.Enabled = false;
                txtFname.Enabled = false;
            }
        }

        private async void chkUSB_CheckedChanged(object sender, EventArgs e)
        {
            if (chkUSB.Checked)
            {
                if (port == null)
                {
                    // Find the COM port the IPG answers on (bridge exposes MCU + nRF ports; PC may have others).
                    // Stay on BLE until the port is open.
                    chkUSB.Enabled = false;
                    labelRX.Text = "Finding USB port...";
                    var (portName, probeMsg) = await Task.Run(ProbeUsbPorts);
                    chkUSB.Enabled = true;
                    Debug.WriteLine("USB probe: " + probeMsg);
                    labelRX.Text = probeMsg;
                    if (portName == null)
                    {
                        chkUSB.Checked = false;
                        return;
                    }
                    try
                    {
                        lock (usbRxBuffer) usbRxBuffer.Clear();
                        port = new SerialPort(portName, UsbBaudRate, Parity.None, 8, StopBits.One);
                        port.DataReceived += OnUSBRX;
                        port.Open();
                        Debug.WriteLine("USB port opened: " + portName);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("USB port open failed: " + ex.Message);
                        labelRX.Text = "USB port open failed";
                        port?.Dispose();
                        port = null;
                        chkUSB.Checked = false;
                        return;
                    }
                }
                useBluetooth = false;
            }
            else
            {
                useBluetooth = true;
                if (port != null)
                {
                    port.DataReceived -= OnUSBRX;
                    try { port.Close(); } catch { }
                    port.Dispose();
                    port = null;
                    lock (usbRxBuffer) usbRxBuffer.Clear();
                    Debug.WriteLine("USB port closed");
                }
            }
        }
    }

    //A class for hashing and signing a private key
    public static class CryptoAuth
    {
        // Step 2: Hash an arbitrary byte[] message with SHA-256.
        // Returns 32 bytes.
        public static byte[] Sha256(byte[] message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));

            // SHA256.HashData is available in .NET 5+. If you're on older .NET, use SHA256.Create().
            return SHA256.HashData(message);
        }

        // Step 3: Sign a 32-byte SHA-256 hash with ECDSA P-256 using a raw 32-byte private key.
        // Returns (r,s) as two 32-byte big-endian arrays.
        public static (byte[] r, byte[] s) SignHashP256_RawRs(byte[] hash32, byte[] privateKey32)
        {
            if (hash32 == null) throw new ArgumentNullException(nameof(hash32));
            if (privateKey32 == null) throw new ArgumentNullException(nameof(privateKey32));
            if (hash32.Length != 32) throw new ArgumentException("Expected 32-byte hash (SHA-256).", nameof(hash32));
            if (privateKey32.Length != 32) throw new ArgumentException("Expected 32-byte P-256 private key.", nameof(privateKey32));

            using var ecdsa = CreateEcdsaP256FromPrivateKey(privateKey32);

            // IMPORTANT: SignHash returns DER-encoded ECDSA signature by default.
            byte[] derSig = ecdsa.SignHash(hash32, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            return (derSig[0..32], derSig[32..64]);
        }

        // Convenience: loads a private key from a text file containing 64 hex chars (32 bytes).
        // Allows comments (#...) and whitespace.
        public static byte[] LoadPrivateKey32FromHexFile(string path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (!File.Exists(path)) throw new FileNotFoundException($"Private key file not found: {path}");

            string text = File.ReadAllText(path);

            // Remove comments and whitespace
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                            .Select(l => l.Trim())
                            .Where(l => l.Length > 0 && !l.StartsWith("#"));
            string hex = string.Concat(lines);

            // Keep only hex characters
            hex = new string(hex.Where(Uri.IsHexDigit).ToArray());

            if (hex.Length != 64)
                throw new FormatException($"Expected 64 hex chars (32 bytes) for P-256 private key. Got {hex.Length}.");

            return HexToBytes(hex);
        }

        // Internal helper functions
        private static ECDsa CreateEcdsaP256FromPrivateKey(byte[] privateKey32)
        {
            // For P-256, the "D" parameter is the 32-byte private key.
            // This creates a keypair. (Public key derived internally.)
            var ecParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privateKey32
            };

            return ECDsa.Create(ecParams);
        }

        private static byte[] HexToBytes(string hex)
        {
            if (hex.Length % 2 != 0)
                throw new FormatException("Hex string must have even length.");

            byte[] bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return bytes;
        }
    }

}
