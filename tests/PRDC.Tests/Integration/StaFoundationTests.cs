using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class StaFoundationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task StaAsyncTest_PreservesStaThreadIdentityAndControlLifecycle()
    {
        Assert.AreEqual(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
        int initialThreadId = Environment.CurrentManagedThreadId;
        SynchronizationContext? initialContext = SynchronizationContext.Current;
        Assert.IsNotNull(initialContext);

        await Task.Delay(25, TestContext.CancellationToken);

        Assert.AreEqual(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
        Assert.AreEqual(initialThreadId, Environment.CurrentManagedThreadId);
        Assert.AreSame(initialContext, SynchronizationContext.Current);

        using Panel container = new() { Name = "SmokeContainer" };
        using Label label = new() { Text = "PRDC STA Smoke" };
        container.Controls.Add(label);

        nint handle = container.Handle;
        Assert.AreNotEqual(nint.Zero, handle);
        Assert.IsTrue(container.IsHandleCreated);
        Assert.AreEqual(1, container.Controls.Count);
    }
}
