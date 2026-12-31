using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Config;
using Xunit;

namespace NexaCoder.Tests
{
    // This fixture temporarily changes a process-wide API key. Never run beside config/model tests.
    [CollectionDefinition("Process environment isolation", DisableParallelization = true)]
    public class ProcessEnvironmentIsolation { }

    [Collection("Process environment isolation")]
    public class GeneralSettingsTests
    {
        [Fact]
        public void Owner_yaml_preserves_unknown_fields_and_raw_auth()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.yaml", "llm:\n  model: old\n  apiKey: secret-sentinel\nunknown:\n  nested: keep\n");
            var editor = GeneralSettingsEditor.Open(repo.Root, null, Path.ChangeExtension(user, ".json"));
            Assert.DoesNotContain(editor.Fields, f => f.Effective.Contains("secret-sentinel") || f.Configured.Contains("secret-sentinel"));
            Assert.True(editor.Save(new Dictionary<string,string> { ["llm.model"]="new" }));
            var doc = YamlConfig.Read(user);
            Assert.Equal("keep", (string?)doc["unknown"]!["nested"]);
            Assert.Equal("secret-sentinel", (string?)doc["llm"]!["apiKey"]);
            Assert.Equal("new", (string?)doc["llm"]!["model"]);
            Assert.NotNull(editor.BackupPath);
        }

        [Fact]
        public void Endpoint_change_needs_explicit_credential_clear_or_reference()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app/nexacoder.json", "{\"llm\":{\"baseUrl\":\"http://localhost:1234/v1\",\"apiKey\":\"secret\"}}");
            var user = repo.Write("personal/config.json", "{}");
            var editor = GeneralSettingsEditor.Open(repo.Root, app, user);
            var patch = new Dictionary<string,string> { ["llm.baseUrl"]="http://localhost:4321/v1" };
            Assert.Throws<InvalidDataException>(() => editor.Save(patch));
            patch["llm.apiKey"] = "";
            Assert.True(editor.Save(patch));
            Assert.True(string.IsNullOrEmpty(NexaConfig.LoadDraft(repo.Root, app, user, null, null).Llm.ApiKey));
        }

        [Fact]
        public void External_yaml_creation_invalidates_open_editor()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{}");
            var editor = GeneralSettingsEditor.Open(repo.Root, null, user);
            repo.Write("personal/config.yml", "{}");
            Assert.Throws<InvalidDataException>(() => editor.Save(new Dictionary<string,string> { ["llm.model"]="new" }));
            Assert.Equal("{}", File.ReadAllText(user));
        }

        [Fact]
        public void Named_presets_are_local_and_activation_patches_real_llm()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{}");
            var registry = ModelPresetRegistry.Open(Path.Combine(Path.GetDirectoryName(user)!, "models.json"));
            var preset = new ModelPreset { Name="Local OSS", Model="gpt-oss", BaseUrl="http://localhost:1234/v1", Profile="gpt-oss" };
            registry.Save(new[] { preset });
            Assert.Equal("{}", File.ReadAllText(user));
            var read = ModelPresetRegistry.Open(registry.Path).Entries.Single();
            var editor = GeneralSettingsEditor.Open(repo.Root, null, user);
            Assert.True(editor.Activate(read));
            var loaded = NexaConfig.LoadDraft(repo.Root, null, user, null, null);
            Assert.Equal("gpt-oss", loaded.Llm.Model);
            Assert.Equal("http://localhost:1234/v1", loaded.Llm.BaseUrl);
            Assert.Equal("gpt-oss", loaded.Agent.ModelProfiles["gpt-oss"]);
        }

        [Fact]
        public void Multi_model_yaml_example_loads_each_role_with_own_budget_and_no_keys()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.yaml",File.ReadAllText(Path.Combine(SampleRoot(),"nexacoder.multi-model.example.yaml")));
            var config=NexaConfig.LoadDraft(repo.Root,null,Path.ChangeExtension(user,".json"),null,null);
            Assert.Equal("glm-5.2",config.Llm.Model);
            Assert.Equal("http://127.0.0.1:8000/v1",config.Llm.BaseUrl);
            Assert.Equal(32768,config.Llm.ContextWindow);
            Assert.Equal(4096,config.Llm.GivenMaxOutputTokens);
            Assert.Null(config.Llm.ApiKey);
            Assert.False(config.AutoApprove);
            Assert.Equal("full",NexaCoder.Core.Agent.ModelProfile.For(config).Name);

            var escalation=config.Llm.With(config.Llm.Escalation!);
            Assert.Equal("openai/gpt-oss-120b",escalation.Model);
            Assert.Equal("http://127.0.0.1:8001/v1",escalation.BaseUrl);
            Assert.Equal(8192,escalation.GivenMaxOutputTokens);
            Assert.Null(escalation.ApiKey);

            var vision=config.Llm.ForPictures()!;
            Assert.Equal("qwen3-vl-8b",vision.Model);
            Assert.Equal("http://127.0.0.1:8002/v1",vision.BaseUrl);
            Assert.True(vision.Vision);
            Assert.Equal(2048,vision.GivenMaxOutputTokens);
            Assert.Null(vision.ApiKey);

            var subagent=config.Llm.With(config.Agent.Subagent.Llm!);
            Assert.Equal("openai/gpt-oss-20b",subagent.Model);
            Assert.Equal("http://127.0.0.1:8003/v1",subagent.BaseUrl);
            Assert.Equal(4096,subagent.GivenMaxOutputTokens);
            Assert.Null(subagent.ApiKey);
            Assert.Equal("gpt-oss",NexaCoder.Core.Agent.ModelProfile.For(config.WithLlm(subagent)).Name);
            Assert.True(config.Agent.Subagent.Enabled);
            Assert.Equal("ask",config.Agent.Subagent.Offer);
        }

        [Fact]
        public void Multi_model_registry_example_lists_and_activates_each_preset_offline()
        {
            using var repo=new TempRepo();
            string user=repo.Write("personal/config.json","{}");
            var registry=ModelPresetRegistry.Open(repo.Write("personal/models.json",File.ReadAllText(Path.Combine(SampleRoot(),"models.example.json"))));
            Assert.Equal(5,registry.Entries.Count);
            Assert.Contains(registry.Entries,x=>x.Model=="Muse-Glimmer-1.5-30B-oQ2e");
            foreach(var preset in registry.Entries)
            {
                Assert.Equal("",preset.Credential);
                Assert.True(GeneralSettingsEditor.Open(repo.Root,null,user).Activate(preset));
                var loaded=NexaConfig.LoadDraft(repo.Root,null,user,null,null);
                Assert.Equal(preset.Model,loaded.Llm.Model);
                Assert.Equal(preset.BaseUrl,loaded.Llm.BaseUrl);
                Assert.Equal(preset.ContextWindow,loaded.Llm.ContextWindow);
                Assert.Equal(preset.MaxOutputTokens,loaded.Llm.GivenMaxOutputTokens);
                Assert.Equal(preset.Profile,NexaCoder.Core.Agent.ModelProfile.For(loaded).Name);
                Assert.True(string.IsNullOrEmpty(loaded.Llm.ApiKey));
                Assert.False(loaded.AutoApprove);
            }
        }

        static string SampleRoot()
        {
            var folder=AppDomain.CurrentDomain.BaseDirectory;
            while(!File.Exists(Path.Combine(folder,"NexaCoder.sln")))folder=Path.GetDirectoryName(folder)!;
            return folder;
        }
        [Fact]
        public void Project_model_override_blocks_owner_save()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{}");
            repo.Write("nexacoder.json","{\"llm\":{\"model\":\"project-model\"}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.Equal("project-model", editor.Fields.Single(f=>f.Key=="llm.model").Effective);
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.model"]="owner-model"}));
            Assert.Equal("{}", File.ReadAllText(user));
        }

        [Fact]
        public void Preset_registry_rejects_literal_key_and_stale_external_edit()
        {
            using var repo = new TempRepo();
            var file=repo.Path_("personal/models.json");
            var reg=ModelPresetRegistry.Open(file);
            var preset=new ModelPreset { Name="test",Model="m",Credential="literal-secret" };
            Assert.Throws<InvalidDataException>(()=>reg.Save(new[]{preset}));
            Assert.False(File.Exists(file));
            preset.Credential="";
            reg.Save(new[]{preset});
            var other=ModelPresetRegistry.Open(file);
            preset.Name="changed";
            reg.Save(new[]{preset});
            Assert.Throws<InvalidDataException>(()=>other.Save(Array.Empty<ModelPreset>()));
            Assert.Contains("changed",File.ReadAllText(file));
        }

        [Fact]
        public void Environment_key_never_becomes_raw_content_or_moves_to_new_host()
        {
            using var repo = new TempRepo();
            var old=Environment.GetEnvironmentVariable("NEXACODER_API_KEY");
            try
            {
                Environment.SetEnvironmentVariable("NEXACODER_API_KEY","env-sentinel-secret");
                var user=repo.Write("personal/config.json","{\"llm\":{\"baseUrl\":\"http://localhost:1234/v1\"}}");
                var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
                Assert.DoesNotContain(editor.Fields,f=>f.Effective.Contains("env-sentinel-secret"));
                Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.baseUrl"]="http://localhost:4321/v1",["llm.apiKey"]=""}));
                Assert.DoesNotContain("env-sentinel-secret",File.ReadAllText(user));
                Assert.True(editor.Save(new Dictionary<string,string>{["agent.maxSteps"]="55"}));
                Assert.DoesNotContain("env-sentinel-secret",File.ReadAllText(user));
            }
            finally { Environment.SetEnvironmentVariable("NEXACODER_API_KEY",old); }
        }

        [Fact]
        public void Switching_web_provider_requires_explicit_credential_rebinding()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"web\":{\"search\":{\"provider\":\"brave\",\"apiKey\":\"secret\"}}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["web.search.provider"]="tavily"}));
            Assert.True(editor.Save(new Dictionary<string,string>{["web.search.provider"]="tavily",["web.search.apiKey"]=""}));
            Assert.DoesNotContain("secret",File.ReadAllText(user));
        }

        [Fact]
        public void Disabled_alternate_role_does_not_leave_effective_model()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"llm\":{\"visionModel\":{\"model\":\"vl\"}}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.True(editor.Save(new Dictionary<string,string>{["llm.visionModel"]="false"}));
            Assert.Null(NexaConfig.LoadDraft(repo.Root,null,user,null,null).Llm.VisionModel);
        }

        [Fact]
        public void Forbidden_model_endpoint_is_refused_before_save()
        {
            using var repo = new TempRepo();
            var file=repo.Write("policy/policy.json","{\"llmServers\":[\"localhost:1234\"]}");
            using var policy=CompanyPolicy.Use(CompanyPolicy.LoadFile(file));
            var user=repo.Write("personal/config.json","{\"llm\":{\"baseUrl\":\"http://localhost:1234/v1\"}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.Throws<InvalidDataException>(()=>editor.Activate(new ModelPreset {Name="blocked",Model="m",BaseUrl="http://localhost:4321/v1"}));
            Assert.DoesNotContain("4321",File.ReadAllText(user));
        }

        [Fact]
        public void Preset_activation_selects_automatic_model_specific_client_profile()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"agent\":{\"profile\":\"full\"}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.True(editor.Activate(new ModelPreset {Name="qwen",Model="qwen3-8b",Profile="small"}));
            var loaded=NexaConfig.LoadDraft(repo.Root,null,user,null,null);
            Assert.Equal("auto",loaded.Agent.Profile);
            Assert.Equal("small",loaded.Agent.ModelProfiles["qwen3-8b"]);
        }

        [Fact]
        public void Saving_after_success_needs_fresh_editor()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.True(editor.Save(new Dictionary<string,string>{["agent.maxSteps"]="51"}));
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.model"]="new"}));
            Assert.Contains("51",File.ReadAllText(user));
        }

        [Fact]
        public void Project_source_and_effective_override_are_reported()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"llm\":{\"model\":\"user-model\"}}");
            repo.Write("nexacoder.json","{\"llm\":{\"model\":\"repository-model\"}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            var field=editor.Fields.Single(f=>f.Key=="llm.model");
            Assert.Equal("Repository",field.Source);
            Assert.True(field.Shadowed);
        }

        [Fact]
        public void Repository_effective_endpoint_cannot_hide_owner_key_rebinding()
        {
            using var repo = new TempRepo();
            var app=repo.Write("app/nexacoder.json","{\"llm\":{\"baseUrl\":\"http://localhost:1234/v1\",\"apiKey\":\"owner-secret\"}}");
            var user=repo.Write("personal/config.json","{}");
            repo.Write("nexacoder.json","{\"llm\":{\"baseUrl\":\"http://localhost:4321/v1\"}}");
            Assert.Null(NexaConfig.LoadDraft(repo.Root,app,user,null,null).Llm.ApiKey);
            var editor=GeneralSettingsEditor.Open(repo.Root,app,user);
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.baseUrl"]="http://localhost:4321/v1"}));
            Assert.True(editor.Save(new Dictionary<string,string>{["llm.baseUrl"]="http://localhost:4321/v1",["llm.apiKey"]=""}));
            Assert.True(string.IsNullOrEmpty(NexaConfig.LoadDraft(repo.Root,app,user,null,null).Llm.ApiKey));
        }

        [Fact]
        public void Alternate_role_is_not_activated_by_unrelated_field_edit()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.visionModel.contextWindow"]="8192"}));
            Assert.True(editor.Save(new Dictionary<string,string>{["llm.visionModel"]="true",["llm.visionModel.model"]="vl"}));
            Assert.Equal("vl",NexaConfig.LoadDraft(repo.Root,null,user,null,null).Llm.ForPictures()!.Model);
        }

        [Fact]
        public void Default_permission_choice_preserves_unrelated_rules()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"defaultPermissions\":{\"build\":\"ask\"},\"unknown\":123}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.True(editor.Save(new Dictionary<string,string>{["defaultPermissions.read"]="deny"}));
            var loaded=NexaConfig.LoadDraft(repo.Root,null,user,null,null);
            Assert.Equal(NexaCoder.Core.Permissions.PermissionEffect.Deny,loaded.DefaultPermissions["read"]);
            Assert.Equal(NexaCoder.Core.Permissions.PermissionEffect.Ask,loaded.DefaultPermissions["build"]);
            Assert.Contains("unknown",File.ReadAllText(user));
        }

        [Fact]
        public void Alternate_endpoint_change_cannot_rebind_opaque_request_body()
        {
            using var repo = new TempRepo();
            var user=repo.Write("personal/config.json","{\"llm\":{\"baseUrl\":\"http://localhost:1234/v1\",\"model\":\"m\",\"extraBody\":{\"token\":\"secret\"},\"escalation\":{\"model\":\"m\"}}}");
            var editor=GeneralSettingsEditor.Open(repo.Root,null,user);
            Assert.DoesNotContain(editor.Fields,f=>f.Effective.Contains("secret"));
            Assert.Throws<InvalidDataException>(()=>editor.Save(new Dictionary<string,string>{["llm.escalation.baseUrl"]="http://localhost:4321/v1",["llm.escalation.apiKey"]=""}));
            Assert.DoesNotContain("4321",File.ReadAllText(user));
        }
    }
}
