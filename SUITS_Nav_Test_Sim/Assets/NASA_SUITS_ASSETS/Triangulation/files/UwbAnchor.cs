using System;
using UnityEngine;

namespace UwbSim
{
    /// <summary>A fixed anchor. Place at a known position in the scene.</summary>
    public class UwbAnchor : MonoBehaviour
    {
        [Tooltip("16-bit node ID as hex, e.g. 1A2B")]
        public string idHex = "1A2B";

        public ushort NodeId
        {
            get { try { return Convert.ToUInt16(idHex, 16); } catch { return 0; } }
        }

        /// <summary>Position in the UWB (Z-up) frame, metres.</summary>
        public Vector3 UwbPosition => UwbCoords.FromUnity(transform.position);

        void OnDrawGizmos()
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(transform.position, 0.15f);
        }
    }
}
