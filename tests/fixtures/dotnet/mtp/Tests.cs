using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CMakeWorkflow.Fixture.Mtp;

[TestClass]
public sealed class Tests
{
    [TestMethod]
    public void CoveredCode() => Assert.AreEqual(42, Multiply(6, 7));

    [TestMethod, Ignore("Qualification fixture for skipped test evidence")]
    public void SkippedTest() => Assert.Fail("A skipped test must never execute.");

    private static int Multiply(int left, int right) => left * right;
}
