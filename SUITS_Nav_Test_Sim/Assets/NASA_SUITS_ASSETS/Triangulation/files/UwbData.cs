using System.Collections.Generic;
using UnityEngine;

namespace UwbSim
{
    /// <summary>Unity is Y-up; UWB/DWM1001 uses Z-up. Convert at the boundary only.</summary>
    public static class UwbCoords
    {
        public static Vector3 FromUnity(Vector3 u) => new Vector3(u.x, u.z, u.y);
        public static Vector3 ToUnity(Vector3 w) => new Vector3(w.x, w.z, w.y);
    }

    /// <summary>One anchor's ranging result as the tag's firmware reports it.</summary>
    public struct RangeReport
    {
        public ushort anchorId;        // 16-bit node ID (shown as 4 hex chars in shell output)
        public uint distanceMm;        // millimetres, like the real API
        public byte distanceQf;        // quality factor 0-100
        public Vector3 anchorPosMeters; // UWB frame (x, y, z-up)
    }

    /// <summary>Position as the DWM1001 reports it: int32 millimetres + quality factor.</summary>
    public struct PositionReport
    {
        public int xMm, yMm, zMm;
        public byte qf;
        public Vector3 Meters => new Vector3(xMm, yMm, zMm) * 0.001f;

        public static PositionReport FromMeters(Vector3 m, byte qf)
        {
            return new PositionReport
            {
                xMm = Mathf.RoundToInt(m.x * 1000f),
                yMm = Mathf.RoundToInt(m.y * 1000f),
                zMm = Mathf.RoundToInt(m.z * 1000f),
                qf = qf
            };
        }
    }

    /// <summary>One complete location update: ranges to each responding anchor + solved position.</summary>
    public class LocationFrame
    {
        public bool hasPosition;
        public bool positionIsFresh;
        public PositionReport position;
        public List<RangeReport> ranges = new List<RangeReport>();
    }
}
