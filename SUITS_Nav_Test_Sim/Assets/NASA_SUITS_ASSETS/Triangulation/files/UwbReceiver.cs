using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace UwbSim
{
    /// <summary>
    /// The host side: reads raw bytes from the (simulated) serial port and parses them.
    /// This is the script to adapt for real hardware: swap SimulatedUartPort for
    /// System.IO.Ports.SerialPort and keep the parsing code.
    /// </summary>
    public class UwbReceiver : MonoBehaviour
    {
        public SimulatedUartPort uart;
        public Dwm1001OutputMode expectedMode = Dwm1001OutputMode.TlvApi;
        [Tooltip("TLV mode only: how often to send the dwm_loc_get request.")]
        public float pollRateHz = 10f;
        public bool logRawBytes = false;
        public bool logParsed = true;
        [Tooltip("Optional: the tag's Transform, to show error vs. ground truth.")]
        public Transform groundTruth;
        [Min(0f)]
        [Tooltip("Position changes larger than this need confirmation unless their quality is high enough.")]
        public float positionJumpThresholdMeters = 1f;
        [Min(0f)]
        [Tooltip("Maximum distance between consecutive samples to confirm a large position change.")]
        public float positionConfirmationToleranceMeters = 0.35f;
        [Range(0, 100)]
        [Tooltip("Position fixes below this quality are ignored; the last accepted position is held.")]
        public int minimumPositionQuality = 40;
        [Range(0f, 1f)]
        [Tooltip("EMA response to each accepted fix. Higher values respond faster with less smoothing.")]
        public float positionSmoothingFactor = 0.7f;
        [Range(0, 100)]
        [Tooltip("Large jumps at or above this quality bypass the extra confirmation sample.")]
        public int immediateJumpQuality = 70;

        public Vector3 myPosition;   // metres, UWB frame (Z-up)
        public byte myQuality;

        public event Action<LocationFrame> FrameReceived;
        public LocationFrame Latest { get; private set; }
        public int ParseErrors { get; private set; }

        readonly List<byte> buffer = new List<byte>();
        readonly byte[] readBuf = new byte[256];
        float nextPoll;
        string status = "waiting...";
        bool hasStablePosition;
        PositionReport stablePosition;
        bool hasPendingPosition;
        Vector3 pendingPosition;

        void Update()
        {
            if (expectedMode == Dwm1001OutputMode.TlvApi && Time.time >= nextPoll)
            {
                nextPoll = Time.time + 1f / Mathf.Max(0.1f, pollRateHz);
                uart.Write(new byte[] { 0x0C, 0x00 }); // dwm_loc_get: type 0x0C, length 0
            }

            int n = uart.Read(readBuf);
            if (n == 0) return;

            if (logRawBytes) Debug.Log("RX " + n + " bytes: " + BitConverter.ToString(readBuf, 0, n));
            for (int i = 0; i < n; i++) buffer.Add(readBuf[i]);

            if (expectedMode == Dwm1001OutputMode.TlvApi) ParseTlvStream();
            else ParseTextStream();
        }

        void Publish(LocationFrame f)
        {
            bool rejectedPosition = false;
            bool rejectedQuality = false;
            byte rejectedQualityFactor = 0;
            if (f.hasPosition)
            {
                Vector3 incomingPosition = f.position.Meters;
                float jumpThreshold = Mathf.Max(0f, positionJumpThresholdMeters);
                if (f.position.qf < Mathf.Clamp(minimumPositionQuality, 0, 100))
                {
                    hasPendingPosition = false;
                    rejectedQuality = true;
                    rejectedQualityFactor = f.position.qf;
                }
                else if (!hasStablePosition ||
                    Vector3.Distance(incomingPosition, stablePosition.Meters) <= jumpThreshold)
                {
                    AcceptPosition(f.position);
                }
                else if (f.position.qf >= Mathf.Clamp(immediateJumpQuality, 0, 100))
                {
                    AcceptPosition(f.position);
                }
                else if (hasPendingPosition &&
                         Vector3.Distance(incomingPosition, pendingPosition) <=
                         Mathf.Max(0f, positionConfirmationToleranceMeters))
                {
                    AcceptPosition(f.position);
                }
                else
                {
                    pendingPosition = incomingPosition;
                    hasPendingPosition = true;
                    rejectedPosition = true;
                }
            }

            f.positionIsFresh = f.hasPosition &&
                                f.position.qf >= Mathf.Clamp(minimumPositionQuality, 0, 100) &&
                                !rejectedPosition && !rejectedQuality;
            f.hasPosition = hasStablePosition;
            if (hasStablePosition) f.position = stablePosition;

            Latest = f;
            string truthInfo = "";
            if (groundTruth != null && f.hasPosition)
            {
                Vector3 t = UwbCoords.FromUnity(groundTruth.position);
                Vector3 e = f.position.Meters - t;
                truthInfo = $"  err(xy)={new Vector2(e.x, e.y).magnitude * 100f:F1} cm";
            }
            status = FormatStatus(f) + truthInfo +
                     (rejectedQuality ? $"  (holding previous position: qf={rejectedQualityFactor} below minimum)" : "") +
                     (rejectedPosition ? "  (position jump awaiting confirmation)" : "");
            if (logParsed) Debug.Log(status);
            FrameReceived?.Invoke(f);
            if (f.hasPosition)
            {
                myPosition = f.position.Meters;
                myQuality = f.position.qf;
            }
        }

        void AcceptPosition(PositionReport position)
        {
            if (hasStablePosition)
            {
                float response = Mathf.Clamp01(positionSmoothingFactor);
                Vector3 smoothed = Vector3.Lerp(stablePosition.Meters, position.Meters, response);
                stablePosition = PositionReport.FromMeters(smoothed, position.qf);
            }
            else
            {
                stablePosition = position;
            }
            hasStablePosition = true;
            hasPendingPosition = false;
        }

        static string FormatStatus(LocationFrame f)
        {
            var sb = new StringBuilder();
            foreach (var r in f.ranges)
                sb.Append($"[{r.anchorId:X4} d={r.distanceMm / 1000f:F3}m qf={r.distanceQf}] ");
            if (f.hasPosition)
            {
                var p = f.position.Meters;
                sb.Append($"POS=({p.x:F2}, {p.y:F2}, {p.z:F2}) qf={f.position.qf}");
            }
            else sb.Append("POS=none");
            return sb.ToString();
        }

        // =================== TLV (binary) ===================
        // Reply layout:
        //   40 01 <err>                         return value, err 0 = OK
        //   41 0D <x:i32><y:i32><z:i32><qf:u8>  position, mm, little-endian
        //   49 <len> <count:u8> then per anchor (20 bytes):
        //        <id:u16><dist:u32 mm><qf:u8><x:i32><y:i32><z:i32><qf:u8>
        // Bytes can arrive in pieces, so we only consume a frame once it is complete.

        void ParseTlvStream()
        {
            while (buffer.Count > 0)
            {
                if (buffer[0] != 0x40) { buffer.RemoveAt(0); ParseErrors++; continue; } // resync

                if (buffer.Count < 3) return;
                if (buffer[1] != 0x01) { buffer.RemoveAt(0); ParseErrors++; continue; }
                if (buffer[2] != 0x00) { Debug.LogWarning("Chip returned error " + buffer[2]); buffer.RemoveRange(0, 3); continue; }

                if (buffer.Count < 5) return;
                if (buffer[3] != 0x41 || buffer[4] != 13) { buffer.RemoveAt(0); ParseErrors++; continue; }
                if (buffer.Count < 18) return;

                // Position-only reply (dwm_pos_get) ends here; location reply continues with 0x49.
                if (buffer.Count < 20) return;
                if (buffer[18] != 0x49) { buffer.RemoveAt(0); ParseErrors++; continue; }

                int len = buffer[19];
                int total = 20 + len;
                if (buffer.Count < total) return; // wait for the rest

                int count = buffer[20];
                if (len != 1 + 20 * count) { buffer.RemoveAt(0); ParseErrors++; continue; }

                var f = new LocationFrame();
                f.position = ReadPos(buffer, 5);
                f.hasPosition = f.position.qf > 0;

                int o = 21;
                for (int i = 0; i < count; i++, o += 20)
                {
                    var anchorPos = ReadPos(buffer, o + 7);
                    f.ranges.Add(new RangeReport
                    {
                        anchorId = U16(buffer, o),
                        distanceMm = (uint)I32(buffer, o + 2),
                        distanceQf = buffer[o + 6],
                        anchorPosMeters = anchorPos.Meters
                    });
                }
                buffer.RemoveRange(0, total);
                Publish(f);
            }
        }

        static int I32(List<byte> b, int o) => b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
        static ushort U16(List<byte> b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
        static PositionReport ReadPos(List<byte> b, int o) => new PositionReport
        {
            xMm = I32(b, o), yMm = I32(b, o + 4), zMm = I32(b, o + 8), qf = b[o + 12]
        };

        // =================== Shell (text) ===================

        static readonly Regex LesAnchor = new Regex(
            @"([0-9A-Fa-f]{4})\[(-?\d+\.?\d*),(-?\d+\.?\d*),(-?\d+\.?\d*)\]=(-?\d+\.?\d*)");
        static readonly Regex LesEst = new Regex(
            @"est\[(-?\d+\.?\d*),(-?\d+\.?\d*),(-?\d+\.?\d*),(\d+)\]");

        void ParseTextStream()
        {
            int nl;
            while ((nl = buffer.IndexOf((byte)'\n')) >= 0)
            {
                string line = Encoding.ASCII.GetString(buffer.GetRange(0, nl).ToArray()).Trim();
                buffer.RemoveRange(0, nl + 1);
                if (line.Length == 0) continue;

                try
                {
                    LocationFrame f = null;
                    if (line.StartsWith("DIST,")) f = ParseLec(line);
                    else if (line.Contains("le_us=")) f = ParseLes(line);
                    if (f != null) Publish(f);
                }
                catch (Exception)
                {
                    ParseErrors++; // corrupted/partial line: drop it, keep going
                }
            }
        }

        static float Fl(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        // DIST,3,AN0,1A2B,0.00,0.00,2.50,3.51,AN1,...,POS,1.20,3.40,1.00,95
        // Note: this format carries no per-distance quality factor.
        static LocationFrame ParseLec(string line)
        {
            var t = line.Split(',');
            int n = int.Parse(t[1]);
            var f = new LocationFrame();
            int i = 2;
            for (int k = 0; k < n; k++, i += 6)
            {
                if (t[i] != "AN" + k) throw new FormatException("bad AN tag");
                f.ranges.Add(new RangeReport
                {
                    anchorId = Convert.ToUInt16(t[i + 1], 16),
                    anchorPosMeters = new Vector3(Fl(t[i + 2]), Fl(t[i + 3]), Fl(t[i + 4])),
                    distanceMm = (uint)Mathf.RoundToInt(Fl(t[i + 5]) * 1000f)
                });
            }
            if (i < t.Length && t[i] == "POS")
            {
                f.position = PositionReport.FromMeters(new Vector3(Fl(t[i + 1]), Fl(t[i + 2]), Fl(t[i + 3])), byte.Parse(t[i + 4]));
                f.hasPosition = true;
            }
            return f;
        }

        // 1A2B[0.00,0.00,2.50]=3.51 5C2A[5.00,0.00,2.50]=3.10 ... le_us=6732 est[1.20,3.40,1.00,95]
        static LocationFrame ParseLes(string line)
        {
            var f = new LocationFrame();
            foreach (Match m in LesAnchor.Matches(line))
            {
                f.ranges.Add(new RangeReport
                {
                    anchorId = Convert.ToUInt16(m.Groups[1].Value, 16),
                    anchorPosMeters = new Vector3(Fl(m.Groups[2].Value), Fl(m.Groups[3].Value), Fl(m.Groups[4].Value)),
                    distanceMm = (uint)Mathf.RoundToInt(Fl(m.Groups[5].Value) * 1000f)
                });
            }
            var e = LesEst.Match(line);
            if (e.Success)
            {
                f.position = PositionReport.FromMeters(new Vector3(Fl(e.Groups[1].Value), Fl(e.Groups[2].Value), Fl(e.Groups[3].Value)), byte.Parse(e.Groups[4].Value));
                f.hasPosition = true;
            }
            return f;
        }

        void OnGUI()
        {
            GUI.Label(new Rect(10, 10, 1200, 40), "UWB: " + status + $"   (parse errors: {ParseErrors})");
        }
    }
}
