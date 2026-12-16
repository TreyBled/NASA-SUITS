using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace UwbSim
{
    public enum Dwm1001OutputMode
    {
        TlvApi,   // binary UART API: host sends {0x0C,0x00} (dwm_loc_get), chip replies with TLV frame
        ShellLec, // shell command "lec": CSV lines streamed continuously
        ShellLes  // shell command "les": human-readable lines streamed continuously
    }

    /// <summary>
    /// The DWM1001 acting as a TAG: ranges to each anchor (TWR), solves position with its
    /// on-chip location engine, and writes the result to the UART in the chosen format.
    /// Attach to the moving object.
    /// </summary>
    public class Dwm1001Tag : MonoBehaviour
    {
        public SimulatedUartPort uart;
        public UwbRangingSimulator ranging;
        public UwbAnchor[] anchors;
        public Dwm1001OutputMode mode = Dwm1001OutputMode.TlvApi;
        public float updateRateHz = 10f;
        [Tooltip("With only 3 anchors the chip solves 2D at an assumed height (metres, UWB Z).")]
        public float assumedHeightMeters = 1f;

        // TLV type codes (verify against the DWM1001 Firmware API Guide)
        const byte REQ_POS_GET = 0x02;
        const byte REQ_LOC_GET = 0x0C;
        const byte RESP_RET_VAL = 0x40;
        const byte RESP_POS = 0x41;
        const byte RESP_DIST = 0x49;

        readonly LocationFrame last = new LocationFrame();
        readonly List<byte> rx = new List<byte>();
        readonly byte[] readBuf = new byte[64];
        float nextTick;

        void Update()
        {
            HandleHostBytes();

            if (Time.time >= nextTick)
            {
                nextTick = Time.time + 1f / Mathf.Max(0.1f, updateRateHz);
                Measure();
                if (mode == Dwm1001OutputMode.ShellLec) uart.ChipWrite(FormatLec());
                else if (mode == Dwm1001OutputMode.ShellLes) uart.ChipWrite(FormatLes());
            }
        }

        // ---------------- measurement ----------------

        void Measure()
        {
            last.ranges.Clear();
            foreach (var a in anchors)
                if (a != null && ranging.TryRange(a, transform.position, out var r))
                    last.ranges.Add(r);

            last.hasPosition = false;
            last.position = default;

            if (last.ranges.Count >= 3 && Solve2D(last.ranges, out Vector3 pos, out float rms))
            {
                float avgQf = 0;
                foreach (var r in last.ranges) avgQf += r.distanceQf;
                avgQf /= last.ranges.Count;
                int qf = Mathf.Clamp(Mathf.RoundToInt(Mathf.Min(avgQf, 100f - rms * 400f)), 0, 100);
                last.position = PositionReport.FromMeters(pos, (byte)qf);
                last.hasPosition = true;
            }
        }

        /// <summary>Gauss-Newton least squares on (x,y) at a fixed assumed height.</summary>
        bool Solve2D(List<RangeReport> ranges, out Vector3 result, out float rms)
        {
            result = default; rms = 0;
            int n = ranges.Count;
            var ax = new float[n]; var ay = new float[n]; var hd = new float[n];
            float x = 0, y = 0;
            for (int i = 0; i < n; i++)
            {
                var p = ranges[i].anchorPosMeters;
                float d = ranges[i].distanceMm * 0.001f;
                float dz = p.z - assumedHeightMeters;
                ax[i] = p.x; ay[i] = p.y;
                hd[i] = Mathf.Sqrt(Mathf.Max(d * d - dz * dz, 1e-4f)); // project to horizontal plane
                x += p.x / n; y += p.y / n;
            }

            for (int it = 0; it < 15; it++)
            {
                float a11 = 0, a12 = 0, a22 = 0, b1 = 0, b2 = 0;
                for (int i = 0; i < n; i++)
                {
                    float dx = x - ax[i], dy = y - ay[i];
                    float rng = Mathf.Max(Mathf.Sqrt(dx * dx + dy * dy), 1e-4f);
                    float res = rng - hd[i];
                    float jx = dx / rng, jy = dy / rng;
                    a11 += jx * jx; a12 += jx * jy; a22 += jy * jy;
                    b1 += jx * res; b2 += jy * res;
                }
                float det = a11 * a22 - a12 * a12;
                if (Mathf.Abs(det) < 1e-6f) return false; // anchors collinear: bad geometry
                x -= (a22 * b1 - a12 * b2) / det;
                y -= (a11 * b2 - a12 * b1) / det;
            }

            float sq = 0;
            for (int i = 0; i < n; i++)
            {
                float dx = x - ax[i], dy = y - ay[i];
                float e = Mathf.Sqrt(dx * dx + dy * dy) - hd[i];
                sq += e * e;
            }
            rms = Mathf.Sqrt(sq / n);
            result = new Vector3(x, y, assumedHeightMeters);
            return true;
        }

        // ---------------- shell formats (text) ----------------

        static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);
        static string Hex(ushort id) => id.ToString("X4");

        /// <summary>lec: DIST,n,AN0,id,x,y,z,d,AN1,...,POS,x,y,z,qf</summary>
        string FormatLec()
        {
            var sb = new StringBuilder();
            sb.Append("DIST,").Append(last.ranges.Count);
            for (int i = 0; i < last.ranges.Count; i++)
            {
                var r = last.ranges[i];
                sb.Append(",AN").Append(i).Append(',').Append(Hex(r.anchorId))
                  .Append(',').Append(F(r.anchorPosMeters.x))
                  .Append(',').Append(F(r.anchorPosMeters.y))
                  .Append(',').Append(F(r.anchorPosMeters.z))
                  .Append(',').Append(F(r.distanceMm * 0.001f));
            }
            if (last.hasPosition)
            {
                var m = last.position.Meters;
                sb.Append(",POS,").Append(F(m.x)).Append(',').Append(F(m.y)).Append(',')
                  .Append(F(m.z)).Append(',').Append(last.position.qf);
            }
            return sb.Append("\r\n").ToString();
        }

        /// <summary>les: ID[x,y,z]=d ... le_us=N est[x,y,z,qf]</summary>
        string FormatLes()
        {
            var sb = new StringBuilder();
            foreach (var r in last.ranges)
                sb.Append(Hex(r.anchorId)).Append('[').Append(F(r.anchorPosMeters.x)).Append(',')
                  .Append(F(r.anchorPosMeters.y)).Append(',').Append(F(r.anchorPosMeters.z))
                  .Append("]=").Append(F(r.distanceMm * 0.001f)).Append(' ');
            sb.Append("le_us=").Append(Random.Range(5000, 9000));
            if (last.hasPosition)
            {
                var m = last.position.Meters;
                sb.Append(" est[").Append(F(m.x)).Append(',').Append(F(m.y)).Append(',')
                  .Append(F(m.z)).Append(',').Append(last.position.qf).Append(']');
            }
            return sb.Append("\r\n").ToString();
        }

        // ---------------- TLV binary API ----------------

        void HandleHostBytes()
        {
            int n = uart.ChipRead(readBuf);
            for (int i = 0; i < n; i++) rx.Add(readBuf[i]);

            if (mode != Dwm1001OutputMode.TlvApi) { rx.Clear(); return; }

            while (rx.Count >= 2)
            {
                if (rx[0] == REQ_LOC_GET && rx[1] == 0x00) { uart.ChipWrite(BuildLocGetResponse()); rx.RemoveRange(0, 2); }
                else if (rx[0] == REQ_POS_GET && rx[1] == 0x00) { uart.ChipWrite(BuildPosGetResponse()); rx.RemoveRange(0, 2); }
                else rx.RemoveAt(0); // unknown byte, resync
            }
        }

        // All multi-byte integers are little-endian.
        static void I32(List<byte> o, int v) { o.Add((byte)v); o.Add((byte)(v >> 8)); o.Add((byte)(v >> 16)); o.Add((byte)(v >> 24)); }
        static void U16(List<byte> o, ushort v) { o.Add((byte)v); o.Add((byte)(v >> 8)); }
        static void Pos(List<byte> o, PositionReport p) { I32(o, p.xMm); I32(o, p.yMm); I32(o, p.zMm); o.Add(p.qf); } // 13 bytes

        /// <summary>40 01 00 | 41 0D [x y z qf] | 49 len [count, {id(2) dist(4) qf(1) pos(13)} x count]</summary>
        byte[] BuildLocGetResponse()
        {
            var o = new List<byte> { RESP_RET_VAL, 0x01, 0x00, RESP_POS, 13 };
            Pos(o, last.position);

            int n = Mathf.Min(last.ranges.Count, 12); // length field is one byte: 1 + 20*n <= 255
            o.Add(RESP_DIST);
            o.Add((byte)(1 + 20 * n));
            o.Add((byte)n);
            for (int i = 0; i < n; i++)
            {
                var r = last.ranges[i];
                U16(o, r.anchorId);
                I32(o, (int)r.distanceMm);
                o.Add(r.distanceQf);
                Pos(o, PositionReport.FromMeters(r.anchorPosMeters, 100));
            }
            return o.ToArray();
        }

        /// <summary>40 01 00 | 41 0D [x y z qf]</summary>
        byte[] BuildPosGetResponse()
        {
            var o = new List<byte> { RESP_RET_VAL, 0x01, 0x00, RESP_POS, 13 };
            Pos(o, last.position);
            return o.ToArray();
        }
    }
}
