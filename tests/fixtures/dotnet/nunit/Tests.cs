using NUnit.Framework;

namespace CMakeWorkflow.Fixture.NUnit;

[TestFixture]
public sealed class Tests
{
    [Test]
    public void SelectedCase() => Assert.That(6 * 7, Is.EqualTo(42));

    [Test, Ignore("Qualification fixture for skipped test evidence")]
    public void SkippedCase() => Assert.Fail("A skipped test must never execute.");
}
