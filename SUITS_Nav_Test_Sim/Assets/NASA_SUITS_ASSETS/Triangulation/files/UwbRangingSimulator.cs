using UnityEngine;

namespace UwbSim
{
    /// <summary>
    /// Stands in for the radio physics: turns true geometry into a noisy, sometimes
    /// missing, sometimes biased distance (what a TWR exchange would produce).
    /// </summary>
    public class UwbRangingSimulator : MonoBehaviour
    {
        public float maxRangeMeters = 40f;
        [Tooltip("Gaussian ranging noise, 1 sigma. DWM1001 is roughly 5-10 cm class.")]
        public float noiseStdDevMeters = 0.04f;
        [Range(0f, 1f)] public float dropoutProbability = 0.03f;

        [Header("Non-line-of-sight")]
        [Tooltip("Put obstacles on a layer and select it here. Empty = no NLOS simulation.")]
        public LayerMask obstructionMask;
        public float nlosBiasMin = 0.2f;
        public float nlosBiasMax = 0.8f;

        public bool TryRange(UwbAnchor anchor, Vector3 tagUnityPos, out RangeReport report)
        {
            report = default;

            float trueDist = Vector3.Distance(anchor.transform.position, tagUnityPos);
            if (trueDist > maxRangeMeters) return false;
            if (Random.value < dropoutProbability) return false; // missed reply / timeout

            bool nlos = obstructionMask.value != 0 &&
                        Physics.Linecast(anchor.transform.position, tagUnityPos, obstructionMask);

            float measured = trueDist + Gaussian() * noiseStdDevMeters;
            if (nlos) measured += Random.Range(nlosBiasMin, nlosBiasMax); // NLOS always reads long

            int qf = nlos
                ? Random.Range(15, 50)
                : Mathf.RoundToInt(100f - trueDist * 0.8f - Random.Range(0f, 8f));

            report = new RangeReport
            {
                anchorId = anchor.NodeId,
                anchorPosMeters = anchor.UwbPosition,
                distanceMm = (uint)Mathf.Max(0, Mathf.RoundToInt(measured * 1000f)),
                distanceQf = (byte)Mathf.Clamp(qf, 0, 100)
            };
            return true;
        }

        static float Gaussian() // Box-Muller
        {
            float u1 = Mathf.Max(Random.value, 1e-6f);
            float u2 = Random.value;
            return Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
        }
    }
}
