using System.IO;
using NUnit.Framework;
using QuickFix.DataDictionary;

namespace UnitTests;

// FixPortal dictionaries: Username (553) and Password (554) are optional on the FIX 4.2 Logon,
// and OrdStatusReqID (790) is optional on the FIX 4.4 ExecutionReport. Loads the shipped files,
// so a copy of the fields inside a commented-out block would fail here.
[TestFixture]
public class FixPortalCertificationTagsTest
{
    [TestCase("8_FIX42_FP_QF.xml", "A", 553, "Username")]
    [TestCase("8_FIX42_FP_QF.xml", "A", 554, "Password")]
    [TestCase("9_FIX44_FP_QF.xml", "8", 790, "OrdStatusReqID")]
    public void TagIsOptionalOnMessage(string file, string msgType, int tag, string name)
    {
        DataDictionary dd = new(Path.Combine(TestContext.CurrentContext.TestDirectory, "spec", "FixPortal", file));

        Assert.That(dd.FieldsByTag[tag].Name, Is.EqualTo(name));
        Assert.That(dd.FieldsByTag[tag].FixFldType, Is.EqualTo("STRING"));
        Assert.That(dd.Messages[msgType].Fields.ContainsKey(tag), Is.True);
        Assert.That(dd.Messages[msgType].ReqFields.Contains(tag), Is.False);
    }
}
