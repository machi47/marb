using Marb.Host.Shared;
using Marb.Host.Windows;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Principal;
using System.Text.Json;
using Xunit;

public sealed class HostTests
{
    [Fact]
    public void ProfileTransitions()
    {
        var clock = new FakeTime();
        var policy = new ProfileEvaluator(clock, TimeSpan.FromSeconds(60));
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, false, false, true).Effective);
        Assert.Equal(ProfileMode.Balanced, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, true, true, true).Effective);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ProfileMode.Balanced, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
    }

    [Fact]
    public void EssentialWorkAndLowDisk()
    {
        var policy = new ProfileEvaluator(new FakeTime(), TimeSpan.FromSeconds(60));
        var gaming = policy.Evaluate(ProfileMode.Gaming, false, true, true);
        Assert.True(gaming.Allows(WorkloadKind.DirectPlay));
        Assert.True(gaming.Allows(WorkloadKind.EssentialUpload));
        Assert.False(gaming.Allows(WorkloadKind.Transcode));
        Assert.False(gaming.Allows(WorkloadKind.GpuBackground));
        var low = policy.Evaluate(ProfileMode.Balanced, false, true, false);
        Assert.False(low.Allows(WorkloadKind.EssentialUpload));
        Assert.True(low.Allows(WorkloadKind.DirectPlay));
    }

    [Fact]
    public async Task PermitsCapacityAndFreshness()
    {
        var clock = new FakeTime();
        var current = new ProfileEvaluator(clock, TimeSpan.FromSeconds(60)).Evaluate(ProfileMode.Balanced, false, true, true);
        var gate = new WorkloadGate(_ => ValueTask.FromResult(current), clock, TimeSpan.FromSeconds(15));
        var a = await gate.TryAcquireAsync(WorkloadKind.CpuBackground, TestContext.Current.CancellationToken);
        var b = await gate.TryAcquireAsync(WorkloadKind.DiskBackground, TestContext.Current.CancellationToken);
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.Null(await gate.TryAcquireAsync(WorkloadKind.GpuBackground, TestContext.Current.CancellationToken));
        await a!.DisposeAsync(); await a.DisposeAsync();
        var c = await gate.TryAcquireAsync(WorkloadKind.GpuBackground, TestContext.Current.CancellationToken);
        Assert.NotNull(c);
        await b!.DisposeAsync(); await c!.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.Null(await gate.TryAcquireAsync(WorkloadKind.CpuBackground, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FrameRoundTrip()
    {
        using var stream = new MemoryStream();
        var request = new HostRequest(1, "setProfile", ProfileMode.Gaming);
        await PipeFrames.WriteAsync(stream, request, TestContext.Current.CancellationToken);
        stream.Position = 0;
        Assert.Equal(request, await PipeFrames.ReadAsync<HostRequest>(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectMalformedFrames()
    {
        foreach (byte[] data in new byte[][] { [0,0,0,0], [1,128,0,0], [3,0,0,0,123] })
        {
            using var stream = new MemoryStream(data);
            var error = await Record.ExceptionAsync(async () => { await PipeFrames.ReadAsync<HostRequest>(stream, TestContext.Current.CancellationToken); });
            Assert.True(error is InvalidDataException or EndOfStreamException or JsonException);
        }
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostRequest>("""{"version":1,"operation":"setProfile","mode":99}""", HostWire.Json));
    }

    [Fact]
    public void CommandLineQuoting()
    {
        Assert.Equal("\"\"", WindowsBackgroundRunner.QuoteArgument(""));
        Assert.Equal("\"a b\"", WindowsBackgroundRunner.QuoteArgument("a b"));
        Assert.Equal("\"a\\\"b\"", WindowsBackgroundRunner.QuoteArgument("a\"b"));
        Assert.Equal("\"x\\\\\"", WindowsBackgroundRunner.QuoteArgument("x\\"));
        Assert.Throws<ArgumentException>(() => WindowsBackgroundRunner.QuoteArgument("x\0y"));
    }

    [Fact]
    public async Task NativeJobExitAndPolicyStop()
    {
        // Fixed non-shell executable and synthetic arguments; CRT quoting is not cmd.exe syntax.
        var exe = Path.Combine(Environment.SystemDirectory, "where.exe");
        var runner = new WindowsBackgroundRunner();
        var result = await runner.RunAsync(exe, ["/q", "cmd.exe"], Environment.SystemDirectory,
            20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10), _ => ValueTask.FromResult(true), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.Completed, result.State);
        Assert.Equal(0U, result.ExitCode);
        result = await runner.RunAsync(exe, ["/q", "cmd.exe"], Environment.SystemDirectory,
            20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10), _ => ValueTask.FromResult(false), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.Deferred, result.State);
    }

    [Fact]
    public async Task RunningJobStopsWhenPolicyRevoked()
    {
        // Only local loopback, a fixed bounded fixture; no network destination is user-controlled.
        int checks = 0;
        var exe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var result = await new WindowsBackgroundRunner().RunAsync(exe, ["-n", "30", "127.0.0.1"],
            Environment.SystemDirectory, 20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10),
            _ => ValueTask.FromResult(Interlocked.Increment(ref checks) < 3), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.PolicyStopped, result.State);
        Assert.Null(result.ExitCode);
    }

    [Fact]
    public async Task PowerShellScriptsParse()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "engineering", "lanes.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, "tests", "windows", "Test-MarbInstaller.ps1");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        // A PowerShell 7 parent (e.g. Actions) can supply incompatible module search paths.
        // Native 5.1 fixture uses the OS's own modules, not runner/user-installed modules.
        psi.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path }) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(cts.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await stdout + "\n" + await stderr);
    }

    [Fact]
    public async Task CoreAdapterFailsClosedAndUsesExistingPermit()
    {
        var clock = new FakeTime();
        var host = new FakeHost(clock);
        Marb.Contracts.IWorkloadPolicy contract = new CoreWorkloadPolicy(host, clock,
            new Dictionary<string, WorkloadKind>(StringComparer.Ordinal)
            {
                ["compression"] = WorkloadKind.CpuBackground,
                ["direct-play"] = WorkloadKind.DirectPlay,
                ["essential-upload"] = WorkloadKind.EssentialUpload
            });
        var policy = Assert.IsType<CoreWorkloadPolicy>(contract);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await contract.TryAcquireAsync("unregistered", int.MaxValue, ct));
        var lease = await contract.TryAcquireAsync("compression", 0, ct);
        Assert.NotNull(lease);
        Assert.True(await policy.MayContinueAsync("compression", ct));
        host.Mode = ProfileMode.Gaming;
        Assert.False(await policy.MayContinueAsync("compression", ct));
        Assert.Null(await contract.TryAcquireAsync("compression", int.MaxValue, ct));
        Assert.NotNull(await contract.TryAcquireAsync("essential-upload", 0, ct));
        host.Unavailable = true;
        Assert.Null(await contract.TryAcquireAsync("essential-upload", 0, ct));
        Assert.NotNull(await contract.TryAcquireAsync("direct-play", 0, ct));
        await lease!.DisposeAsync();
    }

    private sealed class FakeHost(FakeTime clock) : IHostPlatform
    {
        public ProfileMode Mode { get; set; } = ProfileMode.Balanced;
        public bool Unavailable { get; set; }
        public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct)
        {
            if (Unavailable) throw new IOException("synthetic");
            var policy = new ProfileEvaluator(clock, TimeSpan.Zero).Evaluate(Mode, false, true, true);
            return ValueTask.FromResult(new HostSnapshot(clock.GetUtcNow(), true, true,
                new DiskStatus(true, 100, 100, false), policy, []));
        }
        public ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask RequestRecoveryAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void IngressLeafPinSanAndPrivateBindValidation()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Marb test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("marb.example.invalid");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.Parse("192.168.1.22"));
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var clock = TimeProvider.System;
        using var certificate = request.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddHours(1));
        var pin = IngressLeafValidation.Fingerprint(certificate);
        var binding = new WindowsIngressBinding(1, "https://marb.example.invalid:8443",
            ["127.0.0.1", "192.168.1.22"], pin, "S-1-5-80-1-2-3-4-5", null);
        IngressLeafValidation.ValidateLeaf(binding, certificate, clock);
        Assert.True(IngressLeafValidation.MatchesPinnedLeaf(certificate, pin, "127.0.0.1", clock));
        Assert.False(IngressLeafValidation.MatchesPinnedLeaf(certificate, new string('0', 64), "127.0.0.1", clock));
        Assert.False(IngressLeafValidation.MatchesPinnedLeaf(certificate, pin, "192.168.1.23", clock));
        Assert.Throws<CryptographicException>(() => IngressLeafValidation.ValidateLeaf(
            binding with { Origin = "https://wrong.example.invalid:8443" }, certificate, clock));
        Assert.Throws<InvalidDataException>(() => (binding with { BindAddresses = ["0.0.0.0"] }).Validate());
        Assert.Throws<InvalidDataException>(() => (binding with { BindAddresses = ["8.8.8.8"] }).Validate());
        Assert.Throws<InvalidDataException>(() => (binding with { Origin = "https://192.168.1.23:8443" }).Validate());
        Assert.Throws<InvalidDataException>(() => (binding with { ExpectedServerId = Guid.Empty }).Validate());
        using var expired = request.CreateSelfSigned(clock.GetUtcNow().AddHours(-2), clock.GetUtcNow().AddHours(-1));
        Assert.False(IngressLeafValidation.MatchesPinnedLeaf(expired, IngressLeafValidation.Fingerprint(expired), "127.0.0.1", clock));
    }

    [Fact]
    public async Task MachineCertificateStoreAndRealPinnedTls()
    {
        // Disposable hosted Windows fixture. No Root-store changes or private export.
        // This deliberately creates only a unique, temporary machine key and leaf.
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            "Machine certificate fixture requires the elevated disposable Windows runner.");
        string keyName = "Marb-CI-" + Guid.NewGuid().ToString("N");
        var parameters = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing | CngKeyUsages.Decryption
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
        using var key = CngKey.Create(CngAlgorithm.Rsa, keyName, parameters);
        try
        {
            using var rsa = new RSACng(key);
            var request = new CertificateRequest("CN=" + keyName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
                { new("1.3.6.1.5.5.7.3.1") }, false));
            var clock = TimeProvider.System;
            using var certificate = request.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddHours(1));
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            try
            {
                store.Add(certificate);
                var pin = IngressLeafValidation.Fingerprint(certificate);
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var binding = new WindowsIngressBinding(1, $"https://127.0.0.1:{port}",
                        ["127.0.0.1"], pin, "S-1-5-80-1-2-3-4-5", null);
                    using var loaded = WindowsIngressCertificateStore.CheckProvisioned(binding, clock);
                    Assert.Equal(pin, IngressLeafValidation.Fingerprint(loaded));
                    Assert.Throws<CryptographicException>(() => WindowsIngressCertificateStore.CheckProvisioned(
                        binding with { Fingerprint = new string('0', 64) }, clock));
                    Assert.Throws<UnauthorizedAccessException>(() => WindowsIngressCertificateStore.LoadForService(binding, clock));
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    var ct = deadline.Token;
                    var accepted = listener.AcceptTcpClientAsync(ct).AsTask();
                    using var client = new TcpClient(AddressFamily.InterNetwork);
                    await client.ConnectAsync(IPAddress.Loopback, port, ct);
                    using var server = await accepted;
                    using var serverTls = new SslStream(server.GetStream());
                    using var clientTls = new SslStream(client.GetStream(), false, (_, leaf, _, _) =>
                        leaf is X509Certificate2 x && IngressLeafValidation.MatchesPinnedLeaf(x, pin, "127.0.0.1", clock));
                    await Task.WhenAll(
                        serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = loaded,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        }, ct),
                        clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = "127.0.0.1",
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        }, ct));
                    Assert.True(clientTls.IsEncrypted && clientTls.IsAuthenticated && serverTls.IsEncrypted);
                    byte[] fixture = [77, 97, 114, 98];
                    await serverTls.WriteAsync(fixture, ct);
                    var received = new byte[fixture.Length];
                    await clientTls.ReadExactlyAsync(received, ct);
                    Assert.Equal(fixture, received);
                }
                finally { listener.Stop(); }
            }
            finally { store.Remove(certificate); }
        }
        finally { key.Delete(); }
    }

    [Fact]
    public void ProtectedGatewayRuntimeBindsDistinctEscrowedKeyAndIdentity()
    {
        string root = Path.Combine(Path.GetTempPath(), "marb-gateway-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "secrets"));
            Directory.CreateDirectory(Path.Combine(root, "provider-keys"));
            Directory.CreateDirectory(Path.Combine(root, "locator-keys"));
            string descriptor = Path.Combine(root, "runtime.json");
            string pfx = Path.Combine(root, "secrets", "key-encryption.pfx");
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(root, "secrets", "runtime-connection.txt"), "synthetic fixture only");
            File.WriteAllText(Path.Combine(root, "secrets", "key-encryption-password.txt"), password);
            var clock = TimeProvider.System;
            using var tlsKey = RSA.Create(2048);
            var tlsRequest = new CertificateRequest("CN=Marb TLS fixture", tlsKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            tlsRequest.CertificateExtensions.Add(san.Build());
            tlsRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using var tls = tlsRequest.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddHours(1));
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=Marb encryption fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
            using var cert = request.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddHours(1));
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, password));
            string sid = "S-1-5-80-1-2-3-4-5";
            Guid server = Guid.NewGuid();
            var spec = new WindowsGatewayRuntimeSpec(1, server, sid,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pfx))).ToLowerInvariant(), true);
            File.WriteAllText(descriptor, JsonSerializer.Serialize(spec, HostWire.Json));
            var deployment = WindowsGatewayDeployment.Read(descriptor);
            var ingress = new WindowsIngressBinding(1, "https://127.0.0.1:8443", ["127.0.0.1"],
                IngressLeafValidation.Fingerprint(tls), sid, server);
            using (var loaded = deployment.LoadKeyEncryptionCertificate(ingress, tls, clock))
                Assert.Equal(IngressLeafValidation.Fingerprint(cert), IngressLeafValidation.Fingerprint(loaded));
            Assert.Equal(server.ToString("D"), deployment.ConfigurationValues()["Marb:Database:ExpectedServerId"]);
            Assert.DoesNotContain(deployment.ConfigurationValues(), x => x.Key.Contains("Migration", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(deployment.ConfigurationValues(), x => x.Value == password);
            Assert.Throws<CryptographicException>(() => deployment.LoadKeyEncryptionCertificate(ingress with { ExpectedServerId = Guid.NewGuid() }, tls, clock));
            File.WriteAllBytes(pfx, tls.Export(X509ContentType.Pkcs12, password));
            Assert.Throws<CryptographicException>(() => deployment.LoadKeyEncryptionCertificate(ingress, tls, clock));
            var reused = spec with { KeyEncryptionPfxSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pfx))).ToLowerInvariant() };
            File.WriteAllText(descriptor, JsonSerializer.Serialize(reused, HostWire.Json));
            Assert.Throws<CryptographicException>(() => WindowsGatewayDeployment.Read(descriptor).LoadKeyEncryptionCertificate(ingress, tls, clock));
            File.WriteAllText(descriptor, JsonSerializer.Serialize(spec with { KeyEscrowAcknowledged = false }, HostWire.Json));
            Assert.Throws<InvalidDataException>(() => WindowsGatewayDeployment.Read(descriptor));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    public static bool DisposableHostedWindows =>
        OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";

    [Fact(Skip = "Requires an isolated GitHub-hosted Windows VM.", SkipUnless = nameof(DisposableHostedWindows))]
    public async Task RealScmActivationRecoveryAndRetainedUninstall()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "engineering", "lanes.json"))) root = root.Parent;
        Assert.NotNull(root);
        var script = Path.Combine(root!.FullName, "tests", "windows", "Test-MarbScmLifecycle.ps1");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var build = Path.Combine(root.FullName, "src", "host", "Marb.Host.Windows", "bin", configuration, "net10.0-windows");
        // When the assembled candidate includes actual core service mode and
        // networking, never silently substitute the synthetic SCM service.
        var apiRoot = Path.Combine(root.FullName, "src", "server", "Marb.Api");
        var canonical = File.Exists(Path.Combine(apiRoot, "WindowsGatewayService.cs")) &&
            File.Exists(Path.Combine(root.FullName, "src", "server", "Marb.Modules.Networking", "Gateway",
                "Marb.Modules.Networking.Gateway.csproj"));
        if (Environment.GetEnvironmentVariable("MARB_REQUIRE_CANONICAL_GATEWAY_SCM") == "1")
            Assert.True(canonical, "Exact assembled canonical Windows gateway source is required.");
        var apiBuild = Path.Combine(apiRoot, "bin", configuration, "net10.0");
        if (canonical)
            Assert.True(File.Exists(Path.Combine(apiBuild, "Marb.Api.exe")), "Canonical gateway must be built by the candidate runner.");
        var credentialFixture = Path.Combine(Path.GetTempPath(), "marb-scm-key-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(credentialFixture);
        TcpListener? unavailableDatabase = null;
        var fixtureServerId = Guid.NewGuid();
        var actualDatabase = false;
        try
        {
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Marb synthetic SCM key", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            File.WriteAllBytes(Path.Combine(credentialFixture, "key.pfx"), certificate.Export(X509ContentType.Pkcs12, password));
            File.WriteAllText(Path.Combine(credentialFixture, "password.txt"), password);
            var runtimeFile = Path.Combine(credentialFixture, "runtime.txt");
            if (canonical)
            {
                var supplied = Environment.GetEnvironmentVariable("MARB_WINDOWS_GATEWAY_CONNECTION_FILE");
                if (supplied is not null || Environment.GetEnvironmentVariable("MARB_WINDOWS_GATEWAY_DB_DISPOSABLE") == "1")
                {
                    Assert.True(Environment.GetEnvironmentVariable("MARB_WINDOWS_GATEWAY_DB_DISPOSABLE") == "1" &&
                        supplied is not null && Path.IsPathFullyQualified(supplied),
                        "Explicit disposable Windows gateway DB fixture required.");
                    Assert.True(Guid.TryParse(Environment.GetEnvironmentVariable("MARB_WINDOWS_GATEWAY_SERVER_ID"), out fixtureServerId) &&
                        fixtureServerId != Guid.Empty, "Fixture canonical UUID required.");
                    var info = new FileInfo(supplied!);
                    Assert.True(info.Exists && info.Length is > 0 and <= 16384 &&
                        !info.Attributes.HasFlag(FileAttributes.ReparsePoint), "Invalid disposable fixture secret.");
                    var connection = File.ReadAllText(info.FullName).TrimEnd('\r', '\n');
                    var parsed = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connection };
                    Assert.True(parsed.TryGetValue("Host", out var host) &&
                        host is string hostname && hostname is "127.0.0.1" or "::1" &&
                        parsed.TryGetValue("Database", out var db) && db is string database &&
                        database.StartsWith("marb_windows_gateway_test", StringComparison.Ordinal),
                        "Only an explicitly named local disposable database is allowed.");
                    File.WriteAllText(runtimeFile, connection);
                    actualDatabase = true;
                }
                else
                {
                    // A held loopback listener with no DB protocol cannot reach
                    // another installed database or any external network.
                    unavailableDatabase = new TcpListener(IPAddress.Loopback, 0);
                    unavailableDatabase.Start();
                    int port = ((IPEndPoint)unavailableDatabase.LocalEndpoint).Port;
                    File.WriteAllText(runtimeFile,
                        $"Host=127.0.0.1;Port={port};Database=marb_windows_gateway_test_unavailable;Username=fixture;Password={password};Timeout=1;Command Timeout=1;SSL Mode=Disable;Pooling=false");
                }
            }
            else File.WriteAllText(runtimeFile, "synthetic fixture only, never a database login");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-HostBuildDirectory", build, "-GatewayFixtureCredentialsDirectory", credentialFixture,
            "-GatewayFixtureServerId", fixtureServerId.ToString("D") }) psi.ArgumentList.Add(arg);
        if (canonical)
        {
            psi.ArgumentList.Add("-CanonicalGatewayBuildDirectory");
            psi.ArgumentList.Add(apiBuild);
            if (actualDatabase) psi.ArgumentList.Add("-CanonicalDatabaseReady");
        }
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(9));
        try { await process.WaitForExitAsync(cts.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        var output = await stdout;
        Assert.True(process.ExitCode == 0, output + "\n" + await stderr);
        Assert.Contains("ACTUAL_MARB_SCM_LIFECYCLE_PASS", output);
        Assert.Contains(canonical
            ? actualDatabase ? "ACTUAL_MARB_CANONICAL_GATEWAY_READY_PASS" : "ACTUAL_MARB_CANONICAL_GATEWAY_OUTAGE_PASS"
            : "ACTUAL_MARB_GATEWAY_ACCOUNT_PASS", output);
        }
        finally
        {
            unavailableDatabase?.Stop();
            Directory.Delete(credentialFixture, recursive: true);
        }
    }

    [Theory]
    [InlineData("importing", ComponentState.Starting, "wsl_importing")]
    [InlineData("preparing", ComponentState.Starting, "wsl_seed_preparing")]
    [InlineData("health-check", ComponentState.Starting, "wsl_stack_starting")]
    [InlineData("stopped", ComponentState.Unavailable, "wsl_stopped")]
    [InlineData("healthy", ComponentState.Degraded, "wsl_stack_unhealthy")]
    [InlineData(null, ComponentState.Degraded, "wsl_stack_unhealthy")]
    public void WslPhaseNeverSubstitutesForEngineHealth(string? phase, ComponentState expected, string reason)
    {
        var status = HostSupervisor.ProjectWslPhase(phase);
        Assert.Equal(expected, status.State);
        Assert.Equal(reason, status.Reason);
        Assert.True(status.Required);
    }

    private sealed class FakeTime : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
        public void Advance(TimeSpan value) => ticks += value.Ticks;
    }
}
