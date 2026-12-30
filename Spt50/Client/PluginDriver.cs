using System;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace CraftQueue
{
    internal sealed class PluginDriver : MonoBehaviour
    {
        internal static Plugin Owner;

        private static bool updateFailed;

        public PluginDriver(IntPtr pointer) : base(pointer)
        {
        }

        private void Update()
        {
            try
            {
                Owner?.DriverUpdate();
            }
            catch (Exception ex)
            {
                if (!updateFailed)
                {
                    updateFailed = true;
                    warn("Update failed, further failures are not logged", ex);
                }
            }
        }

        private void OnDestroy()
        {
            try
            {
                Owner?.DriverDestroy();
            }
            catch (Exception ex)
            {
                warn("OnDestroy failed", ex);
            }
        }
        [HideFromIl2Cpp]
        private static void warn(string message, Exception error)
        {
            Owner?.LogDriverFailure(message + " (" + error.GetType().Name + ": " + error.Message + ").");
        }
    }
}
