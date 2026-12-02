using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PRDC.Tests.Helpers;

[TestClass]
public static class TestAssemblyBootstrap
{
    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // Impede que o WinForms abra o ThreadExceptionDialog modal em falhas de WndProc/Paint,
        // garantindo propagação determinística da exceção para o runner de testes.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: false);
    }
}
