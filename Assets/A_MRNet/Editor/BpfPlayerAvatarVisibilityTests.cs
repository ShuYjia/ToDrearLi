using System.Reflection;
using Bpf.Networking;
using NUnit.Framework;

/// <summary>
/// 回归检查：本机自身头像可视化仅在校准阶段显示，校准完成后隐藏；远端玩家始终可见。
/// </summary>
public sealed class BpfPlayerAvatarVisibilityTests
{
    private static bool InvokeShouldShowVisuals(bool isOwner, BpfSessionPhase phase)
    {
        MethodInfo method = typeof(BpfPlayerAvatar).GetMethod(
            "ShouldShowVisuals", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, "缺少 BpfPlayerAvatar.ShouldShowVisuals");
        return (bool)method.Invoke(null, new object[] { isOwner, phase });
    }

    [Test]
    public void OwnerVisuals_VisibleOnlyWhileCalibrating()
    {
        Assert.That(InvokeShouldShowVisuals(true, BpfSessionPhase.Calibrating), Is.True,
            "校准阶段本机手部方块应可见。");
        Assert.That(InvokeShouldShowVisuals(true, BpfSessionPhase.Playing), Is.False,
            "校准完成后本机手部方块应隐藏。");
        Assert.That(InvokeShouldShowVisuals(true, BpfSessionPhase.Offline), Is.False);
        Assert.That(InvokeShouldShowVisuals(true, BpfSessionPhase.Lobby), Is.False);
    }

    [TestCase(BpfSessionPhase.Offline)]
    [TestCase(BpfSessionPhase.Lobby)]
    [TestCase(BpfSessionPhase.Calibrating)]
    [TestCase(BpfSessionPhase.Playing)]
    public void RemoteVisuals_StayVisibleInEveryPhase(BpfSessionPhase phase)
    {
        Assert.That(InvokeShouldShowVisuals(false, phase), Is.True,
            "远端玩家头像在任何阶段都应可见。");
    }
}
