using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class RdpClientHostTests
{
    private const string ClsidEnvVar = "PRDC_TEST_RDP_CLSID";
    private const string ExcludeEnvVar = "PRDC_TEST_RDP_EXCLUDE_VERSIONS";

    [TestMethod]
    public void GetActiveRdpClassId_WithTestOverrideClsid_ReturnsTrimmedValueWithoutComProbe()
    {
        string? previous = Environment.GetEnvironmentVariable(ClsidEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ClsidEnvVar, "  8B918B82-7985-4C24-89DF-C33AD2BBFBCD  ");

            string classId = RdpClientHost.GetActiveRdpClassId();

            Assert.AreEqual("8B918B82-7985-4C24-89DF-C33AD2BBFBCD", classId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClsidEnvVar, previous);
        }
    }

    [TestMethod]
    public void GetActiveRdpClassId_WhenOverrideIsNone_ThrowsClassNotAvailableComException()
    {
        string? previous = Environment.GetEnvironmentVariable(ClsidEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ClsidEnvVar, "NONE");

            COMException ex = Assert.ThrowsExactly<COMException>(() => RdpClientHost.GetActiveRdpClassId());

            Assert.AreEqual(unchecked((int)0x80040111), ex.HResult);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClsidEnvVar, previous);
        }
    }

    [TestMethod]
    public void ProbeControlForTesting_WhenAllCandidateVersionsExcludedByParameter_ReturnsNullWithoutComProbe()
    {
        string? previous = Environment.GetEnvironmentVariable(ExcludeEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ExcludeEnvVar, null);

            RdpClientHost.RdpControlDescriptor? descriptor = RdpClientHost.ProbeControlForTesting("11,10,9,8,7,6");

            Assert.IsNull(descriptor);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExcludeEnvVar, previous);
        }
    }

    [TestMethod]
    public void ProbeControlForTesting_WhenAllCandidateVersionsExcludedByEnvVar_ReturnsNullWithoutComProbe()
    {
        string? previous = Environment.GetEnvironmentVariable(ExcludeEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ExcludeEnvVar, "11, 10, 9, 8, 7, 6");

            RdpClientHost.RdpControlDescriptor? descriptor = RdpClientHost.ProbeControlForTesting(null);

            Assert.IsNull(descriptor);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExcludeEnvVar, previous);
        }
    }
}
