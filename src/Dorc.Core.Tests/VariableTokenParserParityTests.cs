using System.Text.Json;
using Dorc.Core.VariableResolution;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class VariableTokenParserParityTests
    {
        private sealed class ParityCase
        {
            public string Name { get; set; } = string.Empty;
            public string Input { get; set; } = string.Empty;
            public bool ThrowsInCSharp { get; set; }
            public List<ExpectedToken> Tokens { get; set; } = new();
        }

        private sealed class ExpectedToken
        {
            public string Kind { get; set; } = string.Empty;
            public string Value { get; set; } = string.Empty;
        }

        [TestMethod]
        public void PropertyParser_MatchesSharedJsonParityFixture()
        {
            var fixturePath = Path.Join(AppContext.BaseDirectory, "Fixtures", "variable-token-parser-cases.json");
            Assert.IsTrue(File.Exists(fixturePath), $"Shared fixture not found at {fixturePath}");

            var json = File.ReadAllText(fixturePath);
            var cases = JsonSerializer.Deserialize<List<ParityCase>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            Assert.IsNotNull(cases);
            Assert.IsTrue(cases.Count > 0);

            var parser = new PropertyParser();
            foreach (var testCase in cases)
            {
                if (testCase.ThrowsInCSharp)
                {
                    Assert.ThrowsExactly<InvalidOperationException>(
                        () => parser.Parse(testCase.Input).ToList(),
                        $"Case '{testCase.Name}' expected InvalidOperationException for input '{testCase.Input}'");
                    continue;
                }

                var actual = parser.Parse(testCase.Input).ToList();
                Assert.AreEqual(testCase.Tokens.Count, actual.Count, $"Case '{testCase.Name}' token count mismatch");
                for (var i = 0; i < testCase.Tokens.Count; i++)
                {
                    var expected = testCase.Tokens[i];
                    if (expected.Kind == "variable")
                    {
                        Assert.IsInstanceOfType<PropertyToken>(actual[i], $"Case '{testCase.Name}' token {i} expected PropertyToken");
                        Assert.AreEqual(expected.Value, ((PropertyToken)actual[i]).Value, $"Case '{testCase.Name}' token {i} value mismatch");
                    }
                    else
                    {
                        Assert.IsInstanceOfType<StaticToken>(actual[i], $"Case '{testCase.Name}' token {i} expected StaticToken");
                        Assert.AreEqual(expected.Value, ((StaticToken)actual[i]).Value, $"Case '{testCase.Name}' token {i} value mismatch");
                    }
                }
            }
        }

        [TestMethod]
        public void PropertyParser_HandlesEmptyAndAdminShareEdgeCases()
        {
            var parser = new PropertyParser();
            Assert.AreEqual(0, parser.Parse(string.Empty).Count());
            Assert.AreEqual(0, parser.Parse(null!).Count());

            // Admin shares at start, after forward slash, and at end-of-string
            Assert.AreEqual("C$", ((StaticToken)parser.Parse("C$").Single()).Value);
            Assert.AreEqual("C$/dir", ((StaticToken)parser.Parse("C$/dir").Single()).Value);
            Assert.AreEqual("a/C$/b", ((StaticToken)parser.Parse("a/C$/b").Single()).Value);
            Assert.AreEqual("ADMIN$", ((StaticToken)parser.Parse("ADMIN$").Single()).Value);
            Assert.AreEqual("srv/admin$/x", ((StaticToken)parser.Parse("srv/admin$/x").Single()).Value);
            Assert.AreEqual("srv/ipc$/y", ((StaticToken)parser.Parse("srv/ipc$/y").Single()).Value);

            // Dollar after drive letter NOT followed by slash or end-of-string is NOT an admin share
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("C$foo").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("ADMIN$foo").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("XADMIN$/foo").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("1$/foo").ToList());
        }

        [TestMethod]
        public void VariableTokenRules_ValidatesNamesAndCharacters()
        {
            Assert.IsFalse(VariableTokenRules.IsValidTokenName(null));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName(string.Empty));
            Assert.IsTrue(VariableTokenRules.IsValidTokenName("Abc_09.x-Y"));
            Assert.IsTrue(VariableTokenRules.IsValidTokenName("DbName_I&R_ODS"));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName("has space"));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName("line1\nline2"));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName("line1\r\nline2"));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName("a/b"));
            Assert.IsFalse(VariableTokenRules.IsValidTokenName("a$b"));

            Assert.IsFalse(VariableTokenRules.TryValidateVariableName(null, out var err1));
            StringAssert.Contains(err1, "Please specify");

            Assert.IsFalse(VariableTokenRules.TryValidateVariableName("   ", out var err2));
            StringAssert.Contains(err2, "Please specify");

            Assert.IsFalse(VariableTokenRules.TryValidateVariableName(new string('a', 65), out var err3));
            StringAssert.Contains(err3, "at most 64");

            Assert.IsFalse(VariableTokenRules.TryValidateVariableName("bad name", out var err4));
            StringAssert.Contains(err4, "may only contain");

            Assert.IsTrue(VariableTokenRules.TryValidateVariableName(new string('a', 64), out var err5));
            Assert.AreEqual(string.Empty, err5);
        }
    }
}
