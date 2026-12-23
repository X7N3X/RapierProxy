using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace RapierProxy;

internal sealed class MihomoTun
{
    private readonly Process process;
    private readonly SafeFileHandle job;
    private readonly HttpClient controller;
    public bool IsRunning => !process.HasExited;

    private MihomoTun(Process process, SafeFileHandle job, HttpClient controller)
    {
        this.process = process;
        this.job = job;
        this.controller = controller;
    }

    public static async Task<MihomoTun> Start(string directory, IPAddress peer, int bridgePort, int controllerPort,
        string secret, string mode, string[] apps, string siteMode, string[] sites, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        initTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var job = CreateChildJob();
        Process? process = null;
        MihomoTun? tunnel = null;
        try
        {
            var command = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mihomo.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "-d", directory, "-f", "-" }) command.ArgumentList.Add(arg);
            foreach (var key in command.Environment.Keys.Where(key => key.StartsWith("CLASH_", StringComparison.OrdinalIgnoreCase)).ToArray())
                command.Environment.Remove(key);
            process = Process.Start(command) ?? throw new InvalidOperationException();
            if (!AssignProcessToJobObject(job, process.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var controller = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{controllerPort}/"),
                Timeout = TimeSpan.FromSeconds(2),
            };
            controller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            tunnel = new MihomoTun(process, job, controller);
            var config = Configuration(peer, bridgePort, controllerPort, secret, mode, apps, siteMode, sites);
            await process.StandardInput.WriteAsync(config.ToJsonString().AsMemory(), initTimeout.Token);
            process.StandardInput.Close();

            while (true)
            {
                initTimeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new InvalidOperationException();
                try
                {
                    using var reply = await controller.GetAsync("version", initTimeout.Token);
                    if (reply.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(125, initTimeout.Token);
            }
            var enabled = config["tun"]!.DeepClone();
            enabled["enable"] = true;
            await tunnel.SetTun(enabled, initTimeout.Token);
            return tunnel;
        }
        catch
        {
            if (tunnel is not null) await tunnel.Stop();
            else
            {
                try { if (process is not null && !process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                finally { process?.Dispose(); job.Dispose(); }
            }
            throw;
        }
    }

    public static JsonObject Configuration(IPAddress peer, int bridgePort, int controllerPort, string secret,
        string mode = "all", string[]? apps = null, string siteMode = "all", string[]? sites = null)
    {
        var config = JsonNode.Parse("""
            {
              "allow-lan":false,"mode":"rule","ipv6":true,"log-level":"error",
              "geo-auto-update":false,"find-process-mode":"off",
              "external-controller":"","secret":"",
              "dns":{
                "enable":true,"ipv6":true,"enhanced-mode":"redir-host",
                "nameserver":["https://1.1.1.1/dns-query#Rapier","https://8.8.8.8/dns-query#Rapier"]
              },
              "tun":{
                "enable":false,"device":"RapierProxy","stack":"mixed","mtu":1400,
                "auto-route":true,"auto-detect-interface":true,"strict-route":true,
                "dns-hijack":["any:53","tcp://any:53"]
              },
              "proxies":[{"name":"Rapier","type":"socks5","server":"127.0.0.1","port":0,
                "username":"rapier","password":"","udp":true}],
              "rules":["MATCH,Rapier"]
            }
            """)!.AsObject();
        config["external-controller"] = $"127.0.0.1:{controllerPort}";
        config["secret"] = secret;
        config["proxies"]![0]!["port"] = bridgePort;
        config["proxies"]![0]!["password"] = secret;
        var appRules = AppRouting.Rules(mode, apps ?? [], Environment.ProcessPath ?? "");
        config["find-process-mode"] = mode == "all" && !SiteRouting.Active(siteMode, sites ?? []) ? "off" : "always";
        config["rules"] = SiteRouting.Rules(appRules, mode, siteMode, sites ?? []);
        if (SiteRouting.Active(siteMode, sites ?? []))
            config["sniffer"] = JsonNode.Parse("""
                {"enable":true,"force-dns-mapping":true,"parse-pure-ip":true,"override-destination":false,
                 "sniff":{"HTTP":{"ports":[80,8080]},"TLS":{"ports":[443,8443]},"QUIC":{"ports":[443,8443]}}}
                """);
        config["tun"]!["route-exclude-address"] = new JsonArray(
            $"{peer}/{(peer.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}");
        return config;
    }

    private async Task SetTun(JsonNode settings, CancellationToken cancellationToken)
    {
        using var response = await controller.PatchAsJsonAsync("configs",
            new JsonObject { ["tun"] = settings }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task Stop()
    {
        try
        {
            if (process.HasExited) return;
            try { await SetTun(new JsonObject { ["enable"] = false }, CancellationToken.None); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException) { }
        finally
        {
            job.Dispose();
            process.Dispose();
            controller.Dispose();
        }
    }

    private static SafeFileHandle CreateChildJob()
    {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limits = new JobLimits { Basic = new BasicLimits { Flags = 0x2000 } };
        if (SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>())) return job;
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        throw new Win32Exception(error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumMemory, MaximumMemory;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadCount, WriteCount, OtherCount, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
