using System.Reflection;
using NUnit.Framework;

/// <summary>
/// 回归检查：Android 启动文件需要覆盖持久化旧副本，避免升级 APK 后仍读取旧 Config.xml。
/// </summary>
public sealed class TexCore_RuntimeAssetServiceTests
{
    private static bool InvokeShouldSkipCopy(bool targetExists, bool overwriteExisting)
    {
        MethodInfo method = typeof(TexCore_RuntimeAssetService).GetMethod(
            "ShouldSkipCopy", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, "缺少 TexCore_RuntimeAssetService.ShouldSkipCopy");
        return (bool)method.Invoke(null, new object[] { targetExists, overwriteExisting });
    }

    [Test]
    public void ExistingTarget_IsSkippedForOnDemandAsset()
    {
        Assert.That(InvokeShouldSkipCopy(true, false), Is.True,
            "普通按需资产目标已存在时应保持跳过。");
    }

    [Test]
    public void ExistingTarget_IsOverwrittenForStartupRefresh()
    {
        Assert.That(InvokeShouldSkipCopy(true, true), Is.False,
            "启动文件必须覆盖设备上的旧持久化副本。");
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    public void MissingTarget_IsAlwaysCopied(bool targetExists, bool overwriteExisting)
    {
        Assert.That(InvokeShouldSkipCopy(targetExists, overwriteExisting), Is.False);
    }
}
