using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace UwbSim
{
    /// <summary>
    /// A fake serial wire between the tag chip and the host. Bytes are released at the
    /// baud rate (10 bits per byte, 8N1), so frames arrive spread out and may be split
    /// across reads, exactly like a real SerialPort. Optional corruption for parser testing.
    /// </summary>
    public class SimulatedUartPort : MonoBehaviour
    {
        public int baudRate = 115200; // DWM1001 default UART speed
        [Range(0f, 0.05f)] public float byteDropProbability = 0f;
        [Range(0f, 0.05f)] public float byteCorruptProbability = 0f;

        readonly Queue<byte> chipToWire = new Queue<byte>();
        readonly Queue<byte> hostRx = new Queue<byte>();
        readonly Queue<byte> hostToChip = new Queue<byte>();
        float byteBudget;

        // ---- chip side ----
        public void ChipWrite(byte[] data) { foreach (var b in data) chipToWire.Enqueue(b); }
        public void ChipWrite(string text) { ChipWrite(Encoding.ASCII.GetBytes(text)); }

        public int ChipRead(byte[] buffer)
        {
            int n = 0;
            while (n < buffer.Length && hostToChip.Count > 0) buffer[n++] = hostToChip.Dequeue();
            return n;
        }

        // ---- host side (mirrors SerialPort.BytesToRead / Read / Write) ----
        public int BytesToRead => hostRx.Count;

        public int Read(byte[] buffer)
        {
            int n = 0;
            while (n < buffer.Length && hostRx.Count > 0) buffer[n++] = hostRx.Dequeue();
            return n;
        }

        public void Write(byte[] data) { foreach (var b in data) hostToChip.Enqueue(b); }

        void Update()
        {
            byteBudget += Time.deltaTime * baudRate / 10f;
            while (byteBudget >= 1f && chipToWire.Count > 0)
            {
                byteBudget -= 1f;
                byte b = chipToWire.Dequeue();
                if (Random.value < byteDropProbability) continue;
                if (Random.value < byteCorruptProbability) b = (byte)Random.Range(0, 256);
                hostRx.Enqueue(b);
            }
            if (chipToWire.Count == 0) byteBudget = Mathf.Min(byteBudget, 1f);
        }
    }
}
