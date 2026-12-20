using System.Collections.Generic;
using MixedReality.Toolkit.SpatialManipulation;
using UnityEngine;

namespace Bpf.Networking
{
    /// <summary>
    /// 组合式抓取门控：网络占用、业务步骤、前置条件等各自登记自己的
    /// 允许/阻止状态，只有全部登记方都允许时才启用 ObjectManipulator。
    ///
    /// 之前多个脚本直接写 manipulator.enabled，后写的一方会覆盖先写的一方：
    /// 网络释放会把未来步骤的物体重新打开，步骤启用又会盖掉远端占用。
    /// 这里把“谁允许抓取”与“最终组件开关”分离，避免互相覆盖。
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(ObjectManipulator))]
    public sealed class BpfGrabGate : MonoBehaviour
    {
        private readonly Dictionary<object, bool> gates = new Dictionary<object, bool>();
        private ObjectManipulator manipulator;

        private void Awake()
        {
            manipulator = GetComponent<ObjectManipulator>();
        }

        /// <summary>取得（必要时补挂）指定抓取物上的门控组件。</summary>
        public static BpfGrabGate For(ObjectManipulator target)
        {
            if (target == null)
            {
                return null;
            }

            BpfGrabGate gate = target.GetComponent<BpfGrabGate>();
            if (gate == null)
            {
                gate = target.gameObject.AddComponent<BpfGrabGate>();
            }

            return gate;
        }

        /// <summary>登记某个业务方对抓取物的允许状态。</summary>
        public static void SetGate(ObjectManipulator target, object owner, bool allowed)
        {
            BpfGrabGate gate = For(target);
            if (gate != null)
            {
                gate.SetGate(owner, allowed);
            }
        }

        /// <summary>业务方退出或销毁时移除自己的门控，不影响其他登记方。</summary>
        public static void ClearGate(ObjectManipulator target, object owner)
        {
            if (target == null || owner == null)
            {
                return;
            }

            BpfGrabGate gate = target.GetComponent<BpfGrabGate>();
            if (gate != null)
            {
                gate.ClearGate(owner);
            }
        }

        /// <summary>登记或更新本业务方的抓取许可。</summary>
        public void SetGate(object owner, bool allowed)
        {
            if (owner == null)
            {
                return;
            }

            gates[owner] = allowed;
            Apply();
        }

        /// <summary>移除本业务方的门控；其他登记方仍然有效。</summary>
        public void ClearGate(object owner)
        {
            if (owner == null)
            {
                return;
            }

            if (gates.Remove(owner))
            {
                Apply();
            }
        }

        /// <summary>当前是否所有登记方都允许抓取。</summary>
        public bool IsAllowed
        {
            get
            {
                foreach (bool allowed in gates.Values)
                {
                    if (!allowed)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private void Apply()
        {
            if (manipulator == null)
            {
                manipulator = GetComponent<ObjectManipulator>();
            }

            if (manipulator == null)
            {
                return;
            }

            manipulator.enabled = IsAllowed;
        }
    }
}
