using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using NexaSwarmer.Core;
using Xunit;
namespace NexaSwarmer.Tests
{
    public sealed class ReleaseTests
    {
        sealed class Repo : IDisposable
        {
            public string Root = Path.Combine(Path.GetTempPath(),"swarm-release-test-"+Guid.NewGuid().ToString("N"));
            public string GitExe = @"C:\Program Files\Git\cmd\git.exe";
            public string Base, Candidate;
            public Job Job;
            public ProjectProfile Profile;
            public Repo()
            {
                Directory.CreateDirectory(Path.Combine(Root,"repo"));
                Git("init -q");
                File.WriteAllText(Path.Combine(Root,"repo","Calc.cs"),"value=1\n");
                Git("add Calc.cs"); Git("commit -qm base"); Base=Git("rev-parse HEAD").Trim();
                Git("checkout -qb candidate");
                File.WriteAllText(Path.Combine(Root,"repo","Calc.cs"),"value=2\n");
                Git("add Calc.cs"); Git("commit -qm fix"); Candidate=Git("rev-parse HEAD").Trim();
                Git("checkout -q --detach "+Base);
                Job=new Job{Id=Guid.NewGuid().ToString("N"),ProjectId="fixture",Stage=Stage.Approved,CandidateSha=Candidate,VerifiedSha=Candidate};
                Job.History.Add(new StageEvent{Stage=Stage.Plan,Result=new StageResult{Success=true,CandidateSha=Base}});
                Profile=new ProjectProfile{Id="fixture",Repository=Path.Combine(Root,"repo"),GitExecutable=GitExe};
                Job.ProfileRevision=Profile.Revision();
            }
            public string Git(string args)
            {
                using var p=Process.Start(new ProcessStartInfo(GitExe,"-c user.name=fixture -c user.email=fixture@localhost -c commit.gpgsign=false -c core.hooksPath=NUL "+args){WorkingDirectory=Path.Combine(Root,"repo"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})!;
                var s=p.StandardOutput.ReadToEnd();p.WaitForExit();Assert.Equal(0,p.ExitCode);return s;
            }
            public ReleaseManifest Prepare(bool evidence=true,string? sha=null,string? target=null) => new ReleasePreparation(Path.Combine(Root,"audit")).Prepare(Job,Profile,new PrepareReleaseRequest{CandidateSha=sha??Candidate,TargetSha=target??Base},_=>evidence);
            public void Dispose(){foreach(var file in Directory.GetFiles(Root,"*",SearchOption.AllDirectories)) File.SetAttributes(file,FileAttributes.Normal); Directory.Delete(Root,true);}
        }
        [Fact] public void IntegratedCandidateMustReallyBeAnAncestorOfSourceHead()
        {
            using var r=new Repo();
            Assert.Throws<InvalidOperationException>(()=>ReleasePreparation.VerifyIntegratedBase(r.Profile,new[]{r.Candidate}));
            Assert.Equal(r.Base,r.Git("rev-parse HEAD").Trim());
            r.Git("checkout -q --detach "+r.Candidate); // fixture owner integration, verifier does not change HEAD
            string? checkedHead=null;
            Assert.Equal(r.Candidate,ReleasePreparation.VerifyIntegratedBase(r.Profile,new[]{r.Candidate},(sha,head)=>{Assert.Equal(r.Candidate,sha);checkedHead=head;}));
            Assert.Equal(r.Candidate,checkedHead);
            Assert.Equal(r.Candidate,r.Git("rev-parse HEAD").Trim());
            File.WriteAllText(Path.Combine(r.Profile.Repository,".git","info","grafts"),"");
            Assert.Throws<InvalidOperationException>(()=>ReleasePreparation.VerifyIntegratedBase(r.Profile,new[]{r.Candidate}));
        }

        [Fact] public void IntegratedVerificationNormalizesInvalidExecutableFailure()
        {
            using var r = new Repo();
            var bad = Path.Combine(r.Root, "not-git.exe");
            File.WriteAllText(bad, "invalid executable fixture");
            r.Profile.GitExecutable = bad;
            Assert.Throws<IOException>(() => ReleasePreparation.VerifyIntegratedBase(r.Profile, new[] { r.Base }));
            Assert.Equal(r.Base, r.Git("rev-parse HEAD").Trim());
        }

        [Fact] public void IntegratedVerificationNormalizesBoundedOutputFailure()
        {
            using var r = new Repo();
            var noisy = Path.Combine(r.Root, "noisy-git.exe");
            using (var compiler = new Microsoft.CSharp.CSharpCodeProvider())
            {
                var result = compiler.CompileAssemblyFromSource(new System.CodeDom.Compiler.CompilerParameters
                { GenerateExecutable = true, OutputAssembly = noisy, GenerateInMemory = false },
                "using System; public static class Fixture { public static void Main() { Console.Error.Write(new string('x', 70000)); } }");
                Assert.False(result.Errors.HasErrors, "Synthetic executable compilation failed.");
            }
            r.Profile.GitExecutable = noisy;
            Assert.Throws<IOException>(() => ReleasePreparation.VerifyIntegratedBase(r.Profile, new[] { r.Base }));
            Assert.Equal(r.Base, r.Git("rev-parse HEAD").Trim());
        }
        [Fact] public void ExactApprovedCandidateCreatesForwardAndReverseArtifactsWithoutMutation()
        {
            using var r=new Repo(); var before=r.Git("status --porcelain"); var manifest=r.Prepare();
            Assert.Equal(r.Candidate,manifest.CandidateSha); Assert.Equal(r.Base,manifest.TargetSha);
            Assert.Contains("Calc.cs",manifest.ChangedFiles);
            Assert.Contains("+value=2",File.ReadAllText(manifest.PatchPath)); Assert.Contains("+value=1",File.ReadAllText(manifest.RollbackPatchPath));
            Assert.True(File.Exists(manifest.ManifestPath)); Assert.True(TestEvidence.IsDigest(manifest.PatchSha256)); Assert.Equal(r.Base,r.Git("rev-parse HEAD").Trim()); Assert.Equal(before,r.Git("status --porcelain"));
        }
        [Fact] public void RejectsWrongCandidateEvidenceAndUnapprovedJob()
        {
            using var r=new Repo();
            Assert.Throws<InvalidOperationException>(()=>r.Prepare(false)); Assert.Throws<InvalidOperationException>(()=>r.Prepare(sha:r.Base));
            r.Job.Stage=Stage.AwaitingApproval; Assert.Throws<InvalidOperationException>(()=>r.Prepare());
        }
        [Fact] public void RejectsDirtyOrMovedTargetWithoutArtifact()
        {
            using var r=new Repo(); File.WriteAllText(Path.Combine(r.Root,"repo","dirty.txt"),"x");
            Assert.Throws<InvalidOperationException>(()=>r.Prepare()); File.Delete(Path.Combine(r.Root,"repo","dirty.txt"));
            r.Git("checkout -q candidate"); Assert.Throws<InvalidOperationException>(()=>r.Prepare());
            Assert.False(Directory.Exists(Path.Combine(r.Root,"audit","releases")));
        }
    }
}

