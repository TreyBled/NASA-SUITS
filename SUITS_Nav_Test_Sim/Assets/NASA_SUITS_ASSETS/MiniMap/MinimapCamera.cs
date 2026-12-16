using UnityEngine;

namespace UwbSim
{
    /// <summary>
    /// A camera that follows the UWB tag from above, for a minimap view.
    /// </summary>
    /// 
    public class MinimapCamera : MonoBehaviour
    {
        [SerializeField] private UwbReceiver player;
        [SerializeField] private float height = 100f;
        [SerializeField] private bool rotateWithPlayer = true;

        private void LateUpdate()
        {
            if (player == null) return;

            // Follow the player's position, staying high above
            transform.position = UwbCoords.ToUnity(player.myPosition) + new Vector3(0f, height, 0f);

            // Keep looking straight down; optionally rotate so "up" on the map = player forward
            // float yaw = rotateWithPlayer ? player.eulerAngles.y : 0f;
            transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        }
    }
}