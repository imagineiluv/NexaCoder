using System;
using System.IO;
using System.Linq;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class ProfileTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "swarm-profile-" + Guid.NewGuid().ToString("N"));
        public ProfileTests() => Directory.CreateDirectory(root);
        ProjectProfile Profile()
        {
            var executable = Path.Combine(root, "tool.exe");
            File.WriteAllText(executable, "");
            return new ProjectProfile { Id = "demo", Repository = root, GitExecutable = executable,
                TestExecutable = executable, TestArguments = { "{trx}" }, ModelEndpoint = "https://one.example/v1",
                Model = "base", ApiKeyEnvironment = "BASE_KEY", AllowTrustedExecution = true };
        }

        [Fact]
        public void RoleTuningRecognizesMuseAndGlmAndHonorsExplicitOverrides()
        {
            var p = Profile();
            p.Model = "Muse-Glimmer-1.5-30B-oQ2e";
            p.RoleModels[Stage.Review] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "glm-5.2" };
            p.RoleTunings = new System.Collections.Generic.Dictionary<Stage, RoleTuning> { [Stage.Develop] = new RoleTuning { MaxSteps = 12 } };
            Assert.Equal(4096, p.TuningFor(Stage.Plan).ContextWindow);
            Assert.Equal("low", p.TuningFor(Stage.Plan).ReasoningEffort);
            Assert.Equal("none", p.TuningFor(Stage.Review).ReasoningEffort);
            Assert.Equal(12, p.TuningFor(Stage.Develop).MaxSteps);
            Assert.Equal(8192, p.TuningFor(Stage.Review).ContextWindow);
            p.RoleTunings[Stage.Develop].MaxOutputTokens = 8192;
            Assert.Throws<ArgumentException>(() => p.ValidateDefinition());
        }

        [Fact]
        public void ReviewChunkingDoesNotLoseAnyDiffText()
        {
            var source = new string('a', 14001) + "\nchanged\n" + new string('b', 20001);
            var parts = ReviewChunks.Split(source, 6000);
            Assert.All(parts, chunk => Assert.InRange(chunk.Length, 1, 6000));
            Assert.Equal(source, string.Concat(parts));
            Assert.Throws<ArgumentException>(() => ReviewChunks.Split(source, 0));
        }

        [Fact]
        public void OverridesNeverInheritCredentialEvenWhenEndpointMatches()
        {
            var p = Profile();
            p.RoleModels[Stage.Develop] = new RoleModel { Endpoint = "https://two.example/v1", Model = "dev" };
            p.RoleModels[Stage.Review] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "review" };
            p.RoleModels[Stage.QaPlan] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "qa", ApiKeyEnvironment = "QA_KEY" };
            p.Validate();
            Assert.Equal("BASE_KEY", p.ModelFor(Stage.Plan).ApiKeyEnvironment);
            Assert.Null(p.ModelFor(Stage.Develop).ApiKeyEnvironment);
            Assert.Null(p.ModelFor(Stage.Review).ApiKeyEnvironment);
            Assert.Equal("QA_KEY", p.ModelFor(Stage.QaPlan).ApiKeyEnvironment);
            Assert.Equal(new[] { "BASE_KEY", "QA_KEY" }, p.SecretReferences().OrderBy(x => x));
            Assert.Throws<ArgumentException>(() => p.ModelFor(Stage.Test));
        }

        [Theory]
        [InlineData("file:///tmp/a", "dev", null)]
        [InlineData("https://me:secret@two.example/v1", "dev", null)]
        [InlineData("https://two.example/v1", "", null)]
        [InlineData("https://two.example/v1", "dev", "literal secret")]
        public void InvalidRoleOverrideRejected(string endpoint, string model, string? keyRef)
        {
            var p = Profile(); p.RoleModels[Stage.Develop] = new RoleModel { Endpoint = endpoint, Model = model, ApiKeyEnvironment = keyRef };
            Assert.Throws<ArgumentException>(() => p.Validate());
        }

        [Theory]
        [InlineData("pAtH")]
        [InlineData("NEXACODER_USER_DIR")]
        [InlineData("MSBUILDDISABLENODEREUSE")]
        public void RuntimeVariablesAreNotValidCredentialReferences(string key)
        {
            var p = Profile();
            p.ApiKeyEnvironment = key;
            Assert.Throws<ArgumentException>(() => p.ValidateDefinition());
            p.ApiKeyEnvironment = "BASE_KEY";
            p.RoleModels[Stage.Develop] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "dev", ApiKeyEnvironment = key };
            Assert.Throws<ArgumentException>(() => p.ValidateDefinition());
        }
        [Fact]
        public void DifferentEndpointsCannotShareNamedCredential()
        {
            var p = Profile(); p.RoleModels[Stage.Develop] = new RoleModel { Endpoint = "https://two.example/v1", Model = "dev", ApiKeyEnvironment = "BASE_KEY" };
            Assert.Throws<ArgumentException>(() => p.Validate());
        }

        [Fact]
        public void CatalogAtomicSnapshotAndStaleWriteRejected()
        {
            string path = Path.Combine(root, "server.json");
            var catalog = new ProfileCatalog(path);
            var a = catalog.Read();
            a.Config.Projects.Add(Profile());
            var saved = catalog.Save(a.Revision, a.Config);
            Assert.NotEqual(a.Revision, saved.Revision);
            Assert.Single(new ProfileCatalog(path).Read().Config.Projects);
            Assert.Throws<InvalidOperationException>(() => catalog.Save(a.Revision, a.Config));
            saved.Config.Projects[0].Model = "unsaved";
            Assert.Equal("base", catalog.Read().Config.Projects[0].Model);
            var invalid = catalog.Read(); invalid.Config.Port++;
            Assert.Throws<ArgumentException>(() => catalog.Save(invalid.Revision, invalid.Config));
            Assert.Equal(saved.Revision, new ProfileCatalog(path).Read().Revision);
        }

        [Fact]
        public void CatalogRefusesExternalEditInsteadOfOverwritingIt()
        {
            string path = Path.Combine(root, "server.json");
            var catalog = new ProfileCatalog(path); var snapshot = catalog.Read();
            File.WriteAllText(path, "{\"port\":18766,\"projects\":[]}");
            Assert.Throws<InvalidOperationException>(() => catalog.Save(snapshot.Revision, snapshot.Config));
            Assert.Contains("18766", File.ReadAllText(path));
        }

        [Fact]
        public void QaPlanningIsIndependentAndDoesNotQualifyEvidence()
        {
            using var store = new JobStore(Path.Combine(root, "jobs"));
            var j = store.Create("demo", "task", "profile-revision", true);
            var plan = store.ClaimNext()!;
            store.Finish(plan.Id, plan.Lease!, new StageResult { Success = true });
            var qa = store.ClaimNext()!;
            Assert.Equal(Stage.QaPlan, qa.Stage);
            Assert.Throws<InvalidOperationException>(() => store.Approve(j.Id, "0123456789012345678901234567890123456789"));
            store.Finish(qa.Id, qa.Lease!, new StageResult { Success = true, Detail = "QA plan", Tests = 100, ExitCode = 0 });
            Assert.Equal(Stage.Develop, store.Get(j.Id).Stage);
            Assert.Null(store.Get(j.Id).VerifiedSha);
        }

        [Fact]
        public void CatalogNeverPublishesRejectedActiveProjectChange()
        {
            string path = Path.Combine(root, "server.json");
            var catalog = new ProfileCatalog(path);
            var snapshot = catalog.Read(); snapshot.Config.Projects.Add(Profile());
            var first = catalog.Save(snapshot.Revision, snapshot.Config);
            var changed = catalog.Read(); changed.Config.Projects[0].Model = "changed";
            Assert.Throws<InvalidOperationException>(() => catalog.Save(changed.Revision, changed.Config,
                (_, __) => throw new InvalidOperationException("Pending job uses project.")));
            Assert.Equal(first.Revision, catalog.Read().Revision);
            Assert.Equal("base", new ProfileCatalog(path).Read().Config.Projects[0].Model);
        }

        [Fact]
        public void DisabledProfileMayBeSavedButCannotRun()
        {
            var p = Profile(); p.AllowTrustedExecution = false;
            p.ValidateDefinition();
            Assert.Throws<ArgumentException>(() => p.Validate());
        }

        [Fact]
        public void CatalogRejectsCrossProjectCredentialMixing()
        {
            var a = Profile(); var b = Profile(); b.Id = "second"; b.ModelEndpoint = "https://different.example/v1";
            var cfg = new ServerConfig { Projects = { a, b } };
            Assert.Throws<ArgumentException>(() => cfg.Validate());
        }

        [Fact]
        public void EffectiveCredentialsCheckedBeforeAdmission()
        {
            var p = Profile();
            p.RoleModels[Stage.QaPlan] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "qa", ApiKeyEnvironment = "QA_KEY" };
            p.RoleModels[Stage.Develop] = new RoleModel { Endpoint = p.ModelEndpoint, Model = "dev" };
            Assert.Empty(p.MissingCredentialRoles(name => name == "BASE_KEY" ? "dummy" : null));
            p.EnableQaPlan = true;
            Assert.Equal(new[] { Stage.QaPlan }, p.MissingCredentialRoles(name => name == "BASE_KEY" ? "dummy" : null));
            Assert.Contains(Stage.Plan, p.MissingCredentialRoles(_ => null));
        }

        [Fact]
        public void TeamMetadataPersistsAndCannotDefineAnExecutableRole()
        {
            var p = Profile();
            var before = p.Revision();
            p.TeamName = "Automation team";
            p.RoleGuidance = new System.Collections.Generic.Dictionary<Stage, RoleGuidance>
            { [Stage.Plan] = new RoleGuidance { DisplayName = "Architect", Guidance = "Prefer clear acceptance criteria." } };
            p.Validate();
            Assert.NotEqual(before, p.Revision());
            var roundtrip = System.Text.Json.JsonSerializer.Deserialize<ProjectProfile>(
                System.Text.Json.JsonSerializer.Serialize(p, JobStore.Json), JobStore.Json)!;
            Assert.Equal("Architect", roundtrip.GuidanceFor(Stage.Plan).DisplayName);
            Assert.Equal(p.Revision(), roundtrip.Revision());
            roundtrip.RoleGuidance![Stage.Test] = new RoleGuidance { DisplayName = "Custom" };
            Assert.Throws<ArgumentException>(() => roundtrip.Validate());
        }

        [Fact]
        public void LegacyNullMetadataDoesNotChangeStoredRevision()
        {
            var p = Profile();
            var serialized = System.Text.Json.JsonSerializer.Serialize(p, JobStore.Json);
            Assert.DoesNotContain("teamName", serialized);
            Assert.DoesNotContain("roleGuidance", serialized);
            Assert.Null(p.GuidanceFor(Stage.Review).DisplayName);
        }

        [Fact]
        public void AdmissionRequiresExplicitProtectedTestScope()
        {
            var p = Profile();
            p.Validate(); // old profile is readable, not launchable without owner scope
            Assert.Throws<ArgumentException>(() => p.ValidateTestProtection());
            p.ProtectedTestPaths = new System.Collections.Generic.List<string> { "qa/Check.cs" };
            p.ValidateTestProtection();
            Assert.Throws<InvalidOperationException>(() => p.RequireTrackedTestScope(new[] { "src/Calc.cs" }));
            p.RequireTrackedTestScope(new[] { "qa/Check.cs", "src/Calc.cs" });
        }

        [Theory]
        [InlineData("qa/Check.cs", true)]
        [InlineData("QA\\CHECK.CS", true)]
        [InlineData("qa2/Check.cs", false)]
        [InlineData("src/Calc.csproj", true)]
        [InlineData("Directory.Build.props", true)]
        [InlineData("src/Tests/Check.cs", true)]
        [InlineData("src/CalcTests.cs", true)]
        [InlineData("src/Calc.cs", false)]
        public void TestProtectionIncludesOwnerScopeAndBuildMetadata(string file, bool expected)
        {
            var p = Profile();
            p.ProtectedTestPaths = new System.Collections.Generic.List<string> { "qa" };
            Assert.Equal(expected, p.IsProtectedTestPath(file));
        }

        [Theory]
        [InlineData("../qa")]
        [InlineData("C:/qa")]
        [InlineData("qa/*")]
        [InlineData("qa/")]
        [InlineData("qa/.")]
        [InlineData("qa/.. ")]
        public void InvalidProtectionPathRejected(string scope)
        {
            var p = Profile();
            p.ProtectedTestPaths = new System.Collections.Generic.List<string> { scope };
            Assert.Throws<ArgumentException>(() => p.ValidateDefinition());
        }

        [Fact]
        public void BaselineRejectsAnyProtectedPathChangeIncludingRenamedFrom()
        {
            var p = Profile();
            p.ProtectedTestPaths = new System.Collections.Generic.List<string> { "Check.cs" };
            Assert.Throws<InvalidOperationException>(() => p.RequireUnchangedTestScope(new[] { "src/Calc.cs", "Check.cs", "CheckOld.cs" }));
            p.RequireUnchangedTestScope(new[] { "src/Calc.cs" });
        }

        public void Dispose() { try { Directory.Delete(root, true); } catch { } }
    }
}
