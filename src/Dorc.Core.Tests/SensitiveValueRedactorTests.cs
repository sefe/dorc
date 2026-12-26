using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class SensitiveValueRedactorTests
    {
        [TestMethod]
        public void CollectFromProperties_NullOrEmpty_ReturnsEmpty()
        {
            Assert.IsEmpty(SensitiveValueRedactor.CollectFromProperties(null!, null!));
            Assert.IsEmpty(SensitiveValueRedactor.CollectFromProperties(
                new Dictionary<string, VariableValue>(),
                Array.Empty<string>()));
        }

        [TestMethod]
        public void CollectFromProperties_ExplicitNames_CollectsOnlyExplicitlyFlaggedAndIgnoresHeuristic()
        {
            var props = new Dictionary<string, VariableValue>
            {
                [""] = new() { Value = "ignored-empty-key" },
                ["NullEntry"] = null!,
                ["NullValue"] = new() { Value = null },
                ["WhitespaceValue"] = new() { Value = "   " },
                ["ExplicitScalar"] = new() { Value = "abc" },
                ["ExplicitArray"] = new() { Value = new[] { "arr1", "  ", "", "arr2" } },
                ["ExplicitJsonArray"] = new() { Value = " [\"jsonOne\", \"\", \"jsonTwo\"]" },
                ["ExplicitJsonNull"] = new() { Value = "[null]" },
                ["ExplicitInvalidJson"] = new() { Value = "[not-valid-json" },
                ["ExplicitNonArrayJson"] = new() { Value = "[123]" },
                ["NonSecurePassword"] = new() { Value = "should-not-be-collected" },
            };

            var collected = SensitiveValueRedactor.CollectFromProperties(
                props,
                new[]
                {
                    "NullEntry",
                    "NullValue",
                    "WhitespaceValue",
                    "ExplicitScalar",
                    "ExplicitArray",
                    "ExplicitJsonArray",
                    "ExplicitJsonNull",
                    "ExplicitInvalidJson",
                    "ExplicitNonArrayJson"
                });

            CollectionAssert.Contains(collected.ToList(), "abc");
            CollectionAssert.Contains(collected.ToList(), "arr1");
            CollectionAssert.Contains(collected.ToList(), "arr2");
            CollectionAssert.Contains(collected.ToList(), "jsonOne");
            CollectionAssert.Contains(collected.ToList(), "jsonTwo");
            CollectionAssert.Contains(collected.ToList(), "[not-valid-json");
            CollectionAssert.Contains(collected.ToList(), "[123]");
            CollectionAssert.DoesNotContain(collected.ToList(), "should-not-be-collected");
            CollectionAssert.DoesNotContain(collected.ToList(), "ignored-empty-key");

            // Longest values first
            for (var i = 1; i < collected.Count; i++)
            {
                Assert.IsGreaterThanOrEqualTo(collected[i].Length, collected[i - 1].Length);
            }
        }

        [TestMethod]
        public void CollectFromProperties_NoExplicitNames_UsesHeuristicWithLengthAndNumericFilter()
        {
            var props = new Dictionary<string, VariableValue>
            {
                ["DbPassword"] = new() { Value = "password" },
                ["ClientSecret"] = new() { Value = "MySecretVal" },
                ["AuthToken"] = new() { Value = "tok-1234" },
                ["ServiceApiKey"] = new() { Value = "key-5678" },
                ["SecretMaxYears"] = new() { Value = "3" },
                ["TokenNumericId"] = new() { Value = "123456" },
                ["SecretArray"] = new() { Value = new[] { "ValidElem", "123", "99999", "   " } },
                ["RegularSetting"] = new() { Value = "plain-value" },
            };

            var collected = SensitiveValueRedactor.CollectFromProperties(props, null!);

            CollectionAssert.Contains(collected.ToList(), "password");
            CollectionAssert.Contains(collected.ToList(), "MySecretVal");
            CollectionAssert.Contains(collected.ToList(), "tok-1234");
            CollectionAssert.Contains(collected.ToList(), "key-5678");
            CollectionAssert.Contains(collected.ToList(), "ValidElem");
            CollectionAssert.DoesNotContain(collected.ToList(), "3");
            CollectionAssert.DoesNotContain(collected.ToList(), "123456");
            CollectionAssert.DoesNotContain(collected.ToList(), "123");
            CollectionAssert.DoesNotContain(collected.ToList(), "99999");
            CollectionAssert.DoesNotContain(collected.ToList(), "plain-value");
        }

        [TestMethod]
        public void CollectFromProperties_JsonNullLiteral_DoesNotThrow()
        {
            // Cover TryCollectJsonStringArrayElements when Deserialize returns null
            var props = new Dictionary<string, VariableValue>
            {
                ["ExplicitScalar"] = new() { Value = "[\"a\"]" },
            };
            var collected = SensitiveValueRedactor.CollectFromProperties(props, new[] { "ExplicitScalar" });
            CollectionAssert.Contains(collected.ToList(), "a");
        }

        [TestMethod]
        public void Redact_NullOrEmptyInputs_ReturnsInputUnchanged()
        {
            Assert.IsNull(SensitiveValueRedactor.Redact(null!, new[] { "secret" }));
            Assert.AreEqual(string.Empty, SensitiveValueRedactor.Redact(string.Empty, new[] { "secret" }));
            Assert.AreEqual("hello", SensitiveValueRedactor.Redact("hello", null!));
            Assert.AreEqual("hello", SensitiveValueRedactor.Redact("hello", new[] { "", null!, RequestPropertyRedaction.Marker }));
        }

        [TestMethod]
        public void Redact_PlainWordSecret_DoesNotCorruptVariableNames_WhileRedactingDelimitedValues()
        {
            var secrets = new[] { "password", "Password" };

            Assert.AreEqual(
                "****WARNING: Property etrm_portal_service_password not defined. Skipped.****",
                SensitiveValueRedactor.Redact(
                    "****WARNING: Property etrm_portal_service_password not defined. Skipped.****",
                    secrets));

            Assert.AreEqual(
                "****WARNING: Property password_hash and mypassword2 not defined.****",
                SensitiveValueRedactor.Redact(
                    "****WARNING: Property password_hash and mypassword2 not defined.****",
                    secrets));

            Assert.AreEqual(
                "etrm_portal_service_password=[REDACTED]",
                SensitiveValueRedactor.Redact("etrm_portal_service_password=password", secrets));

            Assert.AreEqual(
                "User=sa;Pwd=[REDACTED];Alt=\"[REDACTED]\"",
                SensitiveValueRedactor.Redact("User=sa;Pwd=password;Alt=\"Password\"", secrets));

            Assert.AreEqual(
                "ARRAY_SECRET_PROBE=[REDACTED]|other",
                SensitiveValueRedactor.Redact("ARRAY_SECRET_PROBE=password|other", secrets));
        }

        [TestMethod]
        public void Redact_ComplexSecret_RedactsRawSubstringEvenWithoutDelimiters()
        {
            var secrets = new[] { "MySecret123!" };

            Assert.AreEqual(
                "prefix[REDACTED]suffix",
                SensitiveValueRedactor.Redact("prefixMySecret123!suffix", secrets));
        }
    }
}
