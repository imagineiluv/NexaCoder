using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
namespace NexaSwarmer.Core
{
    public sealed class PrepareReleaseRequest
    {
        public string CandidateSha { get; set; } = "";
        public string TargetSha { get; set; } = "";
    }
    public sealed class ReleaseManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string Status { get; set; } = "prepared-fast-forward-only";
        public string ReleaseId { get; set; } = "";
        public string JobId { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string CandidateSha { get; set; } = "";
        public string BaselineSha { get; set; } = "";
        public string TargetSha { get; set; } = "";
        public string ProfileRevision { get; set; } = "";
        public DateTimeOffset PreparedUtc { get; set; }
        public DateTimeOffset ApprovedUtc { get; set; }
        public string[] ChangedFiles { get; set; } = Array.Empty<string>();
        public string ManifestPath { get; set; } = "";
        public string PatchPath { get; set; } = "";
        public string RollbackPatchPath { get; set; } = "";
        public string PatchSha256 { get; set; } = "";
        public string RollbackPatchSha256 { get; set; } = "";
        public string? QaEvidenceSha256 { get; set; }
        public string RollbackRequiresHead { get; set; } = "";
    }

    // Generates a local, auditable integration proposal. Never invokes merge, checkout, push, revert or apply.
    public sealed class ReleasePreparation
    {
        readonly string directory;
        const int PatchLimit = 16 * 1024 * 1024;
        const int ListLimit = 1024 * 1024;
        readonly UTF8Encoding utf8 = new UTF8Encoding(false, true);
        public ReleasePreparation(string directory) { this.directory = Path.GetFullPath(directory); }
        public ReleaseManifest Prepare(Job job, ProjectProfile profile, PrepareReleaseRequest request, Func<Job,bool> verifyEvidence)
        {
            if (job.Stage != Stage.Approved || job.Lease != null || !Guid.TryParseExact(job.Id,"N",out _) ||
                !JobStore.IsCommit(request.CandidateSha) || request.CandidateSha != job.VerifiedSha || request.CandidateSha != job.CandidateSha ||
                job.ProjectId != profile.Id || job.ProfileRevision != profile.Revision() || !verifyEvidence(job))
                throw new InvalidOperationException("Exact approved candidate, unchanged configuration and validated QA evidence required.");
            var baseline = job.History.FirstOrDefault(e=>e.Stage==Stage.Plan && e.Result.Success)?.Result.CandidateSha;
            // Only exact baseline fast-forward is conflict-free without re-testing a new merge revision.
            if (!JobStore.IsCommit(baseline) || baseline != request.TargetSha || baseline == request.CandidateSha)
                throw new InvalidOperationException("Expected target must equal the tested source baseline.");
            string root=Path.GetFullPath(profile.Repository).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            CheckPath(root); CheckPath(Path.GetFullPath(profile.GitExecutable));
            string Text(params string[] a)=>utf8.GetString(Git(profile,root,ListLimit,a));
            void CheckTarget()
            {
                if (Text("rev-parse","--show-toplevel").Trim().Replace('/','\\') != root.Replace('/','\\') &&
                    !string.Equals(Text("rev-parse","--show-toplevel").Trim().Replace('/','\\'),root.Replace('/','\\'),StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Repository must be its configured root.");
                if (Text("rev-parse","HEAD").Trim()!=baseline || Text("status","--porcelain=v1","-z","--untracked-files=all","--ignore-submodules=none").Length!=0)
                    throw new InvalidOperationException("Target moved or has local changes; qualify a new candidate before release.");
            }
            CheckTarget();
            if (Text("rev-parse",request.CandidateSha+"^{commit}").Trim()!=request.CandidateSha)
                throw new InvalidOperationException("Verified candidate object is not available.");
            Git(profile,root,ListLimit,"merge-base","--is-ancestor",baseline!,request.CandidateSha);
            var changes=Text("diff","--no-ext-diff","--no-textconv","--no-renames","--name-only","-z",baseline!,request.CandidateSha,"--").Split(new[]{'\0'},StringSplitOptions.RemoveEmptyEntries);
            if (changes.Length==0 || changes.Length>10000 || changes.Any(x=>x.Any(char.IsControl)))
                throw new InvalidOperationException("Empty or unsupported release file list.");
            var args=new[]{"diff","--no-ext-diff","--no-textconv","--no-renames","--binary","--full-index","--no-color"};
            var forward=Git(profile,root,PatchLimit,args.Concat(new[]{baseline!,request.CandidateSha,"--"}).ToArray());
            var reverse=Git(profile,root,PatchLimit,args.Concat(new[]{request.CandidateSha,baseline!,"--"}).ToArray());
            if(forward.Length==0 || reverse.Length==0) throw new InvalidOperationException("Missing patch data.");
            CheckTarget();
            if(!verifyEvidence(job)) throw new InvalidOperationException("QA evidence changed during preparation.");
            CheckPath(directory);
            string id=Guid.NewGuid().ToString("N");
            string output=Path.Combine(directory,"releases",job.Id,id);
            Directory.CreateDirectory(output); CheckPath(output);
            var manifest=new ReleaseManifest{ReleaseId=id,JobId=job.Id,ProjectId=job.ProjectId,ProfileRevision=job.ProfileRevision!,
                PreparedUtc=DateTimeOffset.UtcNow,ApprovedUtc=job.UpdatedUtc,TargetSha=request.TargetSha,BaselineSha=baseline!,CandidateSha=request.CandidateSha,
                ChangedFiles=changes,ManifestPath=Path.Combine(output,"release-manifest.json"),PatchPath=Path.Combine(output,"candidate.patch"),
                RollbackPatchPath=Path.Combine(output,"rollback.patch"),PatchSha256=Hash(forward),RollbackPatchSha256=Hash(reverse),
                RollbackRequiresHead=request.CandidateSha,QaEvidenceSha256=job.History.LastOrDefault(e=>e.Stage==Stage.Test && e.Result.Success)?.Result.EvidenceSha256};
            // Manifest published last: incomplete artifacts from an interrupted write are not valid receipts.
            WriteNew(manifest.PatchPath,forward); WriteNew(manifest.RollbackPatchPath,reverse);
            var temp=manifest.ManifestPath+".pending";
            WriteNew(temp,JsonSerializer.SerializeToUtf8Bytes(manifest,JobStore.Json));
            File.Move(temp,manifest.ManifestPath);
            return manifest;
        }
        static void WriteNew(string path,byte[] bytes)
        {
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes,0,bytes.Length); stream.Flush(true);
        }
        static string Hash(byte[] bytes)
        {
            using var hash=SHA256.Create(); return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
        static void CheckPath(string path)
        {
            for(string? p=path;!string.IsNullOrEmpty(p);p=Path.GetDirectoryName(p))
                if((Directory.Exists(p)||File.Exists(p)) && (File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidOperationException("Reparse path is not permitted for release preparation.");
        }
        public static string VerifyIntegratedBase(ProjectProfile profile, IReadOnlyList<string> ancestorShas, Action<string,string>? beforeAncestry = null)
        {
            if (ancestorShas == null || ancestorShas.Count == 0 || ancestorShas.Count > 32 || ancestorShas.Any(s=>!JobStore.IsCommit(s)))
                throw new ArgumentException("Verified ancestor commits required.");
            string root=Path.GetFullPath(profile.Repository).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            CheckPath(root); CheckPath(Path.GetFullPath(profile.GitExecutable));
            if (RepositoryLane.TryGetStandaloneKey(root)==null || File.Exists(Path.Combine(root,".git","info","grafts")))
                throw new InvalidOperationException("Integrated dependency requires standalone nongrafted repository.");
            string Text(params string[] args)=>Encoding.UTF8.GetString(Git(profile,root,65536,args)).Trim();
            if (!string.Equals(Path.GetFullPath(Text("--no-replace-objects","rev-parse","--show-toplevel")).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),root,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Configured repository root mismatch.");
            string head=Text("--no-replace-objects","rev-parse","HEAD^{commit}");
            if(!JobStore.IsCommit(head))throw new InvalidOperationException("Source HEAD unavailable.");
            foreach(var sha in ancestorShas.Distinct(StringComparer.Ordinal)) { beforeAncestry?.Invoke(sha,head); Git(profile,root,65536,"--no-replace-objects","merge-base","--is-ancestor",sha,head); }
            if(Text("--no-replace-objects","rev-parse","HEAD^{commit}")!=head||File.Exists(Path.Combine(root,".git","info","grafts")))
                throw new InvalidOperationException("Source changed during dependency verification.");
            return head;
        }


        static byte[] Git(ProjectProfile profile,string root,int bound,params string[] args)
        {
            var fixedArgs=new[]{"-c","core.hooksPath=NUL","-c","core.fsmonitor=false","-c","core.quotePath=false","-c","diff.external="};
            var environment=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(string name in new[]{"SystemRoot","WINDIR","PATH","TEMP","TMP","COMSPEC","SystemDrive","ProgramFiles","ProgramFiles(x86)"})
            {
                var value=Environment.GetEnvironmentVariable(name);
                if(!string.IsNullOrWhiteSpace(value))environment[name]=value;
            }
            environment["GIT_CONFIG_NOSYSTEM"]="1";
            environment["GIT_CONFIG_GLOBAL"]="NUL";
            environment["GIT_ALLOW_PROTOCOL"]="";
            environment["GIT_OPTIONAL_LOCKS"]="0";
            environment["GIT_TERMINAL_PROMPT"]="0";
            environment["GIT_NO_LAZY_FETCH"]="1";
            try
            {
                using var owner=OwnedProcess.Start(profile.GitExecutable,fixedArgs.Concat(args).ToArray(),root,environment,true);
                var p=owner.Process;
                var stdout=Drain(owner.StandardOutput!.BaseStream,bound); var stderr=Drain(owner.StandardError!.BaseStream,65536);
                if(!p.WaitForExit(15000)){owner.StopAndWait(TimeSpan.FromSeconds(3));throw new IOException("Git preflight timed out.");}
                owner.StopAndWait(TimeSpan.FromSeconds(3));
                if(!Task.WaitAll(new Task[]{stdout,stderr},3000)||p.ExitCode!=0)
                    throw new InvalidOperationException("Git preflight failed; no release receipt produced.");
                return stdout.Result;
            }
            catch(System.ComponentModel.Win32Exception e)
            {
                // A missing/invalid executable or unsupported atomic job assignment
                // is an unavailable integration proof, not a scheduler failure.
                throw new IOException("Git process could not be safely launched or stopped.",e);
            }
            catch(AggregateException e) when(e.Flatten().InnerExceptions.All(x=>x is IOException || x is System.ComponentModel.Win32Exception || x is OperationCanceledException))
            {
                // Task.WaitAll wraps bounded stream failures. Keep the same
                // recoverable I/O contract as the launcher and do not expose output.
                throw new IOException("Git output could not be safely collected within its limits.",e);
            }
        }
        static async Task<byte[]> Drain(Stream input,int limit)
        {
            using var output=new MemoryStream(); var buffer=new byte[4096]; bool oversized=false;int n;
            while((n=await input.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false))>0)
            {if(n>limit-output.Length){oversized=true;continue;}if(!oversized)output.Write(buffer,0,n);}
            if(oversized)throw new IOException("Git evidence exceeds release size limit.");
            return output.ToArray();
        }
    }
}



