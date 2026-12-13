using System.IO;
using NUnit.Framework;
using QuickFix.DataDictionary;

namespace UnitTests;

// FixPortal dictionary: EffectiveTime and the TargetStrategy tags are live fields of
// NewOrderSingle (D) and OrderCancelReplaceRequest (G) in the FIX 4.4 dictionary. Loads the
// shipped file, so a copy of the fields inside a commented-out block would fail here.
[TestFixture]
public class FixPortalFix44ScheduleTagsTest
{
    [TestCase("D", 168)]
    [TestCase("D", 847)]
    [TestCase("D", 848)]
    [TestCase("D", 849)]
    [TestCase("G", 168)]
    [TestCase("G", 847)]
    [TestCase("G", 848)]
    [TestCase("G", 849)]
    public void ScheduleTagIsOptionalOnOrderMessage(string msgType, int tag)
    {
        DataDictionary dd = new(Path.Combine(TestContext.CurrentContext.TestDirectory, "spec", "FixPortal", "9_FIX44_FP_QF.xml"));

        Assert.That(dd.Messages[msgType].Fields.ContainsKey(tag), Is.True);
        Assert.That(dd.Messages[msgType].ReqFields.Contains(tag), Is.False);
    }
}
