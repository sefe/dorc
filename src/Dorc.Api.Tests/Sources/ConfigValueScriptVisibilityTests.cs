using Dorc.Api.Tests.Mocks;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources;
using NSubstitute;

namespace Dorc.Api.Tests.Sources
{
    /// <summary>
    /// The classification's default is asymmetric, and the asymmetry is the point.
    ///
    /// Existing values default to visible — in the column default — so that adding the column
    /// changes no deployment's behaviour on upgrade. New secure values are created hidden. That
    /// is what makes the classification safe to ship without an estate-wide inventory of which
    /// scripts consume what: nothing breaks today, and administrators tighten per key at their
    /// own pace.
    ///
    /// A symmetric default would force the choice between breaking deployments on day one and
    /// shipping a control that protects nothing new.
    /// </summary>
    [TestClass]
    public class ConfigValueScriptVisibilityTests
    {
        private List<ConfigValue> _stored = null!;
        private IDeploymentContext _context = null!;
        private ConfigValuesPersistentSource _source = null!;

        [TestInitialize]
        public void Setup()
        {
            _stored = new List<ConfigValue>();

            // Built into a local first: GetQueryableMockDbSet configures another substitute
            // internally, and NSubstitute cannot have that happen inside a Returns() argument.
            var configValues = DbContextMock.GetQueryableMockDbSet(_stored);

            _context = Substitute.For<IDeploymentContext>();
            _context.ConfigValues.Returns(configValues);

            var contextFactory = Substitute.For<IDeploymentContextFactory>();
            contextFactory.GetContext().Returns(_context);

            var encryptor = Substitute.For<IPropertyEncryptor>();
            encryptor.EncryptValue(Arg.Any<string>()).Returns(call => "enc:" + call.Arg<string>());

            _source = new ConfigValuesPersistentSource(contextFactory, encryptor);
        }

        [TestMethod]
        public void ANewSecureValueIsCreatedHiddenFromScripts()
        {
            _source.Add(new ConfigValueApiModel
            {
                Key = "SomeNewSecret",
                Value = "s3cret",
                Secure = true,
                VisibleToScripts = false
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
        }

        [TestMethod]
        public void AnOmittedVisibilityIsHiddenForANewSecureValue()
        {
            _source.Add(new ConfigValueApiModel
            {
                Key = "SecretFromAnOlderClient",
                Value = "s3cret",
                Secure = true
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
        }

        /// <summary>
        /// A non-secure value carries no credential, and scripts legitimately consume plenty of
        /// them. Creating those hidden would break working deployments for no gain.
        /// </summary>
        [TestMethod]
        public void ANewNonSecureValueIsVisibleToScripts()
        {
            _source.Add(new ConfigValueApiModel
            {
                Key = "DeploymentLogDir",
                Value = @"\\host\logs",
                Secure = false,
                VisibleToScripts = false
            });

            Assert.IsTrue(_stored.Single().VisibleToScripts,
                "Hiding a non-secure value is not something the creator can ask for by accident.");
        }

        [TestMethod]
        public void ANewSecureValueMayBeCreatedVisibleWhenItsCreatorSaysSo()
        {
            _source.Add(new ConfigValueApiModel
            {
                Key = "DeploymentServiceAccountPassword",
                Value = "s3cret",
                Secure = true,
                VisibleToScripts = true
            });

            Assert.IsTrue(_stored.Single().VisibleToScripts,
                "Some secure values are deployment inputs by design and must stay reachable.");
        }

        /// <summary>
        /// Toggling visibility on a value whose text is unchanged must not be mistaken for a
        /// no-op — the update path handles one property change per request, so the branch order
        /// matters.
        /// </summary>
        [TestMethod]
        public void VisibilityCanBeChangedWithoutChangingTheValue()
        {
            _stored.Add(new ConfigValue
            {
                Id = 7,
                Key = "SomeSecret",
                Value = "enc:s3cret",
                Secure = true,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 7,
                Key = "SomeSecret",
                Secure = true,
                VisibleToScripts = false
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
            Assert.IsFalse(updated.VisibleToScripts, "The classification must survive the round trip.");
        }

        /// <summary>
        /// A client that predates the classification sends no VisibleToScripts at all. That
        /// must read as "unchanged", not as "hidden": otherwise every edit such a client made
        /// to a visible value would withhold it from scripts and drop the edit it was making.
        /// </summary>
        [TestMethod]
        public void AnUnstatedVisibilityLeavesTheClassificationAloneAndAppliesTheEdit()
        {
            _stored.Add(new ConfigValue
            {
                Id = 8,
                Key = "SomeSetting",
                Value = "old",
                Secure = false,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 8,
                Key = "SomeSetting",
                Value = "new",
                Secure = false
            });

            Assert.IsTrue(_stored.Single().VisibleToScripts);
            Assert.AreEqual("new", _stored.Single().Value);
            Assert.IsTrue(updated.VisibleToScripts);
        }

        [TestMethod]
        public void OlderClientUpdatingSecureValueWithoutClassificationPreservesVisibilityAndEncrypts()
        {
            _stored.Add(new ConfigValue
            {
                Id = 18,
                Key = "ExistingVisibleSecret",
                Value = "enc:old-secret",
                Secure = true,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 18,
                Key = "ExistingVisibleSecret",
                Value = "rotated-secret",
                Secure = true,
                VisibleToScripts = null
            });

            Assert.IsTrue(_stored.Single().VisibleToScripts);
            Assert.AreEqual("enc:rotated-secret", _stored.Single().Value);
            Assert.IsTrue(updated.VisibleToScripts);
            _context.Received(1).SaveChanges();
        }

        [TestMethod]
        public void TogglingVisibilityWithEchoedCiphertextDoesNotDoubleEncrypt()
        {
            _stored.Add(new ConfigValue
            {
                Id = 19,
                Key = "EchoedSecret",
                Value = "enc:real-secret",
                Secure = true,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 19,
                Key = "EchoedSecret",
                Value = "enc:real-secret",
                Secure = true,
                VisibleToScripts = false
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
            Assert.AreEqual("enc:real-secret", _stored.Single().Value);
            Assert.IsFalse(updated.VisibleToScripts);
        }

        [TestMethod]
        public void TheClassificationIsReportedBackToCallers()
        {
            var hidden = new ConfigValue
            {
                Id = 1, Key = "Hidden", Value = "enc:x", Secure = true, VisibleToScripts = false
            };
            _stored.Add(hidden);

            // GetAllConfigValues reads through the context method rather than the DbSet.
            _context.GetAllConfigValues().Returns(_stored);

            Assert.IsFalse(_source.GetAllConfigValues(false).Single().VisibleToScripts);
        }

        [TestMethod]
        public void ConvertingNonSecureToSecureHonorsExplicitHiddenClassification()
        {
            _stored.Add(new ConfigValue
            {
                Id = 9,
                Key = "BecomingSecret",
                Value = "plain",
                Secure = false,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 9,
                Key = "BecomingSecret",
                Value = "s3cret",
                Secure = true,
                VisibleToScripts = false
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
            Assert.IsFalse(updated.VisibleToScripts);
        }

        [TestMethod]
        public void ConvertingNonSecureToSecureWithUnstatedVisibilityPreservesExistingClassification()
        {
            _stored.Add(new ConfigValue
            {
                Id = 11,
                Key = "BecomingEncryptedSetting",
                Value = "plain",
                Secure = false,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 11,
                Key = "BecomingEncryptedSetting",
                Value = "s3cret",
                Secure = true,
                VisibleToScripts = null
            });

            Assert.IsTrue(_stored.Single().Secure);
            Assert.AreEqual("enc:s3cret", _stored.Single().Value);
            Assert.IsTrue(_stored.Single().VisibleToScripts,
                "Securing an existing visible value without stating VisibleToScripts must not hide it from deployments.");
            Assert.IsTrue(updated.VisibleToScripts);
        }

        [TestMethod]
        public void ConvertingHiddenSecureToNonSecureRestoresScriptVisibility()
        {
            var encryptor = Substitute.For<IPropertyEncryptor>();
            encryptor.DecryptValue("enc:s3cret").Returns("s3cret");
            var contextFactory = Substitute.For<IDeploymentContextFactory>();
            contextFactory.GetContext().Returns(_context);
            var source = new ConfigValuesPersistentSource(contextFactory, encryptor);

            _stored.Add(new ConfigValue
            {
                Id = 10,
                Key = "NoLongerSecret",
                Value = "enc:s3cret",
                Secure = true,
                VisibleToScripts = false
            });

            var updated = source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 10,
                Key = "NoLongerSecret",
                Secure = false,
                VisibleToScripts = false
            });

            Assert.IsTrue(_stored.Single().VisibleToScripts);
            Assert.IsTrue(updated.VisibleToScripts);
        }

        [TestMethod]
        [DataRow("DORC_Deploy_payments_Username")]
        [DataRow("DORC_Deploy_payments_Password")]
        [DataRow("DORC_ProdDeployPassword")]
        public void DeploymentCredentialKeysCannotBeDuplicatedAcrossIsForProdOnAddOrUpdate(string key)
        {
            _stored.Add(new ConfigValue
            {
                Id = 21,
                Key = key,
                Value = "enc:first",
                Secure = true,
                IsForProd = true,
                VisibleToScripts = false
            });

            Assert.ThrowsExactly<ArgumentException>(() => _source.Add(new ConfigValueApiModel
            {
                Key = key,
                Value = "second",
                Secure = true,
                IsForProd = false
            }));

            _stored.Add(new ConfigValue
            {
                Id = 22,
                Key = key,
                Value = "enc:legacy-duplicate",
                Secure = true,
                IsForProd = false,
                VisibleToScripts = false
            });

            var encryptor = Substitute.For<IPropertyEncryptor>();
            encryptor.DecryptValue(Arg.Any<string>()).Returns("decrypted");
            var contextFactory = Substitute.For<IDeploymentContextFactory>();
            contextFactory.GetContext().Returns(_context);
            var sourceWithDecrypt = new ConfigValuesPersistentSource(contextFactory, encryptor);

            Assert.ThrowsExactly<ArgumentException>(() => sourceWithDecrypt.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 22,
                Key = key,
                Secure = true,
                IsForProd = true
            }));
        }

        [TestMethod]
        public void GetAllConfigValues_DecryptSecure_DecryptsNonWithheldCredentialKeysAndSkipsWithheldKeys()
        {
            _stored.AddRange(new[]
            {
                new ConfigValue
                {
                    Id = 31,
                    Key = "DORC_NonProdDeployPassword",
                    Value = "enc:nonprod-secret",
                    Secure = true,
                    VisibleToScripts = true
                },
                new ConfigValue
                {
                    Id = 32,
                    Key = "DORC_Deploy_payments_Username",
                    Value = "enc:svc-payments",
                    Secure = true,
                    VisibleToScripts = true
                },
                new ConfigValue
                {
                    Id = 33,
                    Key = "DORC_ProdDeployPassword",
                    Value = "enc:prod-secret",
                    Secure = true,
                    VisibleToScripts = true
                },
                new ConfigValue
                {
                    Id = 34,
                    Key = "DORC_Deploy_payments_Password",
                    Value = "enc:payments-secret",
                    Secure = true,
                    VisibleToScripts = true
                }
            });

            var encryptor = Substitute.For<IPropertyEncryptor>();
            encryptor.DecryptValue(Arg.Any<string>())
                .Returns(call => call.Arg<string>().Substring("enc:".Length));
            _context.GetAllConfigValues().Returns(_stored);
            var contextFactory = Substitute.For<IDeploymentContextFactory>();
            contextFactory.GetContext().Returns(_context);
            var sourceWithDecrypt = new ConfigValuesPersistentSource(contextFactory, encryptor);

            var results = sourceWithDecrypt.GetAllConfigValues(decryptSecure: true)
                .ToDictionary(cv => cv.Key, cv => cv.Value);

            Assert.AreEqual("nonprod-secret", results["DORC_NonProdDeployPassword"]);
            Assert.AreEqual("svc-payments", results["DORC_Deploy_payments_Username"]);
            Assert.AreEqual("enc:prod-secret", results["DORC_ProdDeployPassword"]);
            Assert.AreEqual("enc:payments-secret", results["DORC_Deploy_payments_Password"]);
        }

        [TestMethod]
        [DataRow("DORC_ProdDeployPassword")]
        [DataRow("DORC_NonProdDeployPassword")]
        [DataRow("DORC_Deploy_payments_Password")]
        public void DeploymentPasswordKeysRequireSecureTrueOnAddAndUpdate(string configKeyName)
        {
            Assert.ThrowsExactly<ArgumentException>(() => _source.Add(new ConfigValueApiModel
            {
                Key = configKeyName,
                Value = "plaintext-secret",
                Secure = false,
                IsForProd = true
            }));

            _stored.Add(new ConfigValue
            {
                Id = 41,
                Key = configKeyName,
                Value = "enc:stored-secret",
                Secure = true,
                IsForProd = true,
                VisibleToScripts = false
            });

            var encryptor = Substitute.For<IPropertyEncryptor>();
            encryptor.DecryptValue("enc:stored-secret").Returns("stored-secret");
            var contextFactory = Substitute.For<IDeploymentContextFactory>();
            contextFactory.GetContext().Returns(_context);
            var sourceWithDecrypt = new ConfigValuesPersistentSource(contextFactory, encryptor);

            Assert.ThrowsExactly<ArgumentException>(() => sourceWithDecrypt.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 41,
                Key = configKeyName,
                Value = "stored-secret",
                Secure = false,
                IsForProd = true
            }));
        }

        [TestMethod]
        public void UpdateConfigValueScriptVisibility_UpdatesOnlyVisibilityAndPreservesConcurrentTierAndSecret()
        {
            _stored.Add(new ConfigValue
            {
                Id = 51,
                Key = "SharedSecret",
                Value = "enc:untouched-secret",
                Secure = true,
                IsForProd = true,
                VisibleToScripts = true
            });
            _stored.Add(new ConfigValue
            {
                Id = 52,
                Key = "PlainSetting",
                Value = "plain",
                Secure = false,
                IsForProd = false,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValueScriptVisibility(51, visibleToScripts: false);

            var persisted = _stored.Single(cv => cv.Id == 51);
            Assert.IsFalse(persisted.VisibleToScripts);
            Assert.AreEqual(true, persisted.IsForProd, "Visibility-only update must not overwrite concurrent IsForProd changes.");
            Assert.AreEqual("enc:untouched-secret", persisted.Value);
            Assert.IsFalse(updated.VisibleToScripts);
            Assert.AreEqual(true, updated.IsForProd);

            Assert.ThrowsExactly<ArgumentException>(() => _source.UpdateConfigValueScriptVisibility(52, visibleToScripts: false));
            Assert.ThrowsExactly<KeyNotFoundException>(() => _source.UpdateConfigValueScriptVisibility(999, visibleToScripts: true));
        }

        [TestMethod]
        public void UpdatingBothVisibleToScriptsAndValueOnSecureConfigPersistsBothChanges()
        {
            _stored.Add(new ConfigValue
            {
                Id = 19,
                Key = "DualUpdateSecret",
                Value = "enc:old-secret",
                Secure = true,
                VisibleToScripts = true
            });

            var updated = _source.UpdateConfigValue(new ConfigValueApiModel
            {
                Id = 19,
                Key = "DualUpdateSecret",
                Value = "new-secret",
                Secure = true,
                VisibleToScripts = false
            });

            Assert.IsFalse(_stored.Single().VisibleToScripts);
            Assert.AreEqual("enc:new-secret", _stored.Single().Value);
            Assert.IsFalse(updated.VisibleToScripts);
        }
    }
}
