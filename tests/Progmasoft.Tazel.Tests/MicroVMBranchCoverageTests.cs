// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias guest;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Archive;
using Progmasoft.Tazel.MicroVM;
using Xunit;
using GuestAgent = guest::Progmasoft.Tazel.Guest.Agent;
using GuestLibc = guest::Progmasoft.Tazel.Guest.Libc;
using GuestMessageKind = guest::Progmasoft.Tazel.MicroVM.MessageKind;
using GuestProtocol = guest::Progmasoft.Tazel.MicroVM.MicroVMProtocol;
using GuestRunRequest = guest::Progmasoft.Tazel.MicroVM.RunRequest;
using GuestShare = guest::Progmasoft.Tazel.Guest.Share;
using GuestVsockStream = guest::Progmasoft.Tazel.Guest.VsockStream;

namespace Progmasoft.Tazel.Tests;

public sealed class MicroVMBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-mvm-cov-" + Guid.NewGuid().ToString("N"));

    public MicroVMBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task MicroVMProtocolCoversBothHostAndGuestCopiesCompletely()
    {
        var ct = TestContext.Current.CancellationToken;

        // Host copy
        Assert.Equal("0.8.0 2", MicroVMProtocol.ReadyText("0.8.0"));
        Assert.Equal(2, MicroVMProtocol.ProtocolOf("0.8.0 2"));
        Assert.Equal(1, MicroVMProtocol.ProtocolOf("0.7.0"));
        Assert.Equal(1, MicroVMProtocol.ProtocolOf("0.7.0 nope"));

        using (var emptyPayload = new MemoryStream())
        {
            await MicroVMProtocol.WriteAsync(emptyPayload, MessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            emptyPayload.Position = 0;
            var msg = await MicroVMProtocol.ReadAsync(emptyPayload, ct);
            Assert.Equal(MessageKind.Hello, msg!.Value.Kind);
            Assert.Empty(msg.Value.Payload);
        }

        // Negative length header
        using (var neg = new MemoryStream([1, 255, 255, 255, 255]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => MicroVMProtocol.ReadAsync(neg, ct));
        }

        // Truncated header (partial bytes then EOF -> EndOfStreamException)
        using (var partial = new MemoryStream([1, 2]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => MicroVMProtocol.ReadAsync(partial, ct));
        }

        // Header with length > 0 and 0 payload bytes -> ReadExactlyAsync returns false at L136
        using (var noBody = new MemoryStream([1, 5, 0, 0, 0]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => MicroVMProtocol.ReadAsync(noBody, ct));
        }

        // DecodeStatus null branch (L205)
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeStatus(null!));

        // DecodeRun error branches: negative/huge counts, truncated string (length <= payload.Length but > remaining), negative string length
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun([1, 2]));
        var negCount = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(negCount, -1);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(negCount));
        var hugeCount = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(hugeCount, 100_000);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(hugeCount));
        var negStrLen = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(negStrLen.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(negStrLen.AsSpan(4, 4), -1);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(negStrLen));
        var truncStr = new byte[10];
        BinaryPrimitives.WriteInt32LittleEndian(truncStr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(truncStr.AsSpan(4, 4), 8);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(truncStr));

        // Guest copy (Shared/MicroVMProtocol.cs compiled into tazel-guest)
        Assert.Equal("0.8.0 2", GuestProtocol.ReadyText("0.8.0"));
        Assert.Equal(2, GuestProtocol.ProtocolOf("0.8.0 2"));
        Assert.Equal(1, GuestProtocol.ProtocolOf("0.7.0"));
        Assert.Equal(1, GuestProtocol.ProtocolOf("0.7.0 nope"));
        Assert.Equal("/a/b", GuestProtocol.DecodePath(GuestProtocol.EncodePath("/a/b")));
        Assert.Equal(42, GuestProtocol.DecodeStatus(GuestProtocol.EncodeStatus(42)));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeStatus([1]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeStatus(null!));

        var gReq = new GuestRunRequest(["echo", "hi"], new Dictionary<string, string> { ["K"] = "V" }, "/work");
        var gBytes = GuestProtocol.Encode(gReq);
        using (var ms = new MemoryStream())
        {
            await GuestProtocol.WriteAsync(ms, GuestMessageKind.Run, gBytes, ct);
            await GuestProtocol.WriteAsync(ms, GuestMessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            ms.Position = 0;
            var r1 = await GuestProtocol.ReadAsync(ms, ct);
            var decoded = GuestProtocol.DecodeRun(r1!.Value.Payload);
            Assert.Equal(["echo", "hi"], decoded.Arguments);
            Assert.Equal("V", decoded.Environment["K"]);
            Assert.Equal("/work", decoded.Directory);
            var r2 = await GuestProtocol.ReadAsync(ms, ct);
            Assert.Equal(GuestMessageKind.Hello, r2!.Value.Kind);
            Assert.Null(await GuestProtocol.ReadAsync(ms, ct));
        }

        using (var badLen = new MemoryStream([1, 255, 255, 255, 127]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => GuestProtocol.ReadAsync(badLen, ct));
        }

        using (var badNeg = new MemoryStream([1, 255, 255, 255, 255]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => GuestProtocol.ReadAsync(badNeg, ct));
        }

        using (var truncBody = new MemoryStream([1, 10, 0, 0, 0, 1, 2]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => GuestProtocol.ReadAsync(truncBody, ct));
        }

        using (var gNoBody = new MemoryStream([1, 5, 0, 0, 0]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => GuestProtocol.ReadAsync(gNoBody, ct));
        }

        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun([.. gBytes, 0]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun([1, 2]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(negCount));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(hugeCount));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(negStrLen));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(truncStr));
    }

    [Fact]
    public async Task BackendsAndStreamsCoverValidationCapabilitiesAndTransport()
    {
        var ct = TestContext.Current.CancellationToken;

        // UnsupportedBackend
        var unsup = new UnsupportedBackend("fake", "not here");
        Assert.Equal("fake", unsup.Name);
        Assert.Equal("not here", unsup.Unavailable());
        Assert.Equal("none", unsup.GetCapabilities().Guest);
        await Assert.ThrowsAsync<MicroVMException>(() => unsup.GuestIdentityAsync(ct));
        await Assert.ThrowsAsync<MicroVMException>(() => unsup.CreateAsync(new MicroVmSettings([], new MicroVMSize(256, 1), false), ct));

        // MicroVmBackends.Use + Select (unavailable & available)
        using (MicroVmBackends.Use(unsup))
        {
            var err = Assert.Throws<MicroVMException>(MicroVmBackends.Select);
            Assert.Contains("fake: not here", err.Message, StringComparison.Ordinal);
        }

        var okBackend = new FakeBackend(new MicroVmCapabilities(false, 1024, 4, true, "linux-x86_64"));
        using (MicroVmBackends.Use(okBackend))
        {
            Assert.Same(okBackend, MicroVmBackends.Select());
        }

        // MicroVmBackends.Check all validation branches
        MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory(_root, false)], new MicroVMSize(512, 2), false), "test");
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 2), true), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(128, 2), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(2048, 2), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 0), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 8), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory("relative", false)], new MicroVMSize(512, 1), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory("/", false)], new MicroVMSize(512, 1), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory(Path.Combine(_root, "nope"), false)], new MicroVMSize(512, 1), false), "test"));

        // Network allowed capability branch
        var netBackend = new FakeBackend(new MicroVmCapabilities(true, 1024, 4, true, "linux-x86_64"));
        MicroVmBackends.Check(netBackend, new MicroVmSettings([], new MicroVMSize(512, 1), true), "test");

        // CloudHypervisorBackend probe & ForHost
        var ch = new CloudHypervisorBackend();
        Assert.Equal("cloud-hypervisor", ch.Name);
        Assert.True(ch.GetCapabilities().MaxMemoryMiB >= 256);
        _ = ch.Unavailable();
        Assert.NotEmpty(MicroVmBackends.ForHost());

        // ChunkReadStream
        using (var chunks = new ChunkReadStream())
        {
            Assert.True(chunks.CanRead);
            Assert.False(chunks.CanSeek);
            Assert.False(chunks.CanWrite);
            Assert.Throws<NotSupportedException>(() => chunks.Length);
            Assert.Throws<NotSupportedException>(() => chunks.Position);
            Assert.Throws<NotSupportedException>(() => chunks.Position = 0);
            Assert.Throws<NotSupportedException>(() => chunks.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => chunks.SetLength(0));
            Assert.Throws<NotSupportedException>(() => chunks.Write([1], 0, 1));
            chunks.Flush();

            chunks.Add("hello"u8.ToArray());
            chunks.Complete();
            var buf = new byte[2];
            Assert.Equal(2, chunks.Read(buf, 0, 2));
            Assert.Equal("he", Encoding.ASCII.GetString(buf));
            var buf2 = new byte[10];
            Assert.Equal(3, await chunks.ReadAsync(buf2, 0, 10, ct));
            Assert.Equal("llo", Encoding.ASCII.GetString(buf2, 0, 3));
            Assert.Equal(0, await chunks.ReadAsync(buf2.AsMemory(), ct));
        }

        // MessageWriteStream
        var sent = new List<byte[]>();
        using (var writer = new MessageWriteStream((data, _) => { sent.Add(data.ToArray()); return Task.CompletedTask; }))
        {
            Assert.False(writer.CanRead);
            Assert.False(writer.CanSeek);
            Assert.True(writer.CanWrite);
            Assert.Throws<NotSupportedException>(() => writer.Length);
            Assert.Throws<NotSupportedException>(() => writer.Position);
            Assert.Throws<NotSupportedException>(() => writer.Position = 0);
            Assert.Throws<NotSupportedException>(() => writer.Read(new byte[1], 0, 1));
            Assert.Throws<NotSupportedException>(() => writer.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => writer.SetLength(0));
            writer.Flush();
            await writer.FlushAsync(ct);

            await writer.WriteAsync(ReadOnlyMemory<byte>.Empty, ct);
            Assert.Empty(sent);
            writer.Write("ab"u8.ToArray(), 0, 2);
            await writer.WriteAsync("cd"u8.ToArray(), 0, 2, ct);
            Assert.Equal(2, sent.Count);
        }

        // GuestPluginHostTransport normal & MicroVMException -> -1
        var okInstance = new FakeInstance(new FakeGuestSession(Task.FromResult(0)));
        await using (var transport = await GuestPluginHostTransport.StartAsync(okInstance, _root, ct))
        {
            Assert.NotNull(transport.Input);
            Assert.NotNull(transport.Output);
            Assert.Equal("diag", transport.Diagnostics);
            Assert.Equal(0, await transport.Exited);
            transport.Kill();
        }

        var failingInstance = new FakeInstance(new FakeGuestSession(Task.FromException<int>(new MicroVMException("died"))));
        await using (var failTransport = await GuestPluginHostTransport.StartAsync(failingInstance, _root, ct))
        {
            Assert.Equal(-1, await failTransport.Exited);
        }
    }

    [Fact]
    public void MicroVMFilesCheckImageAndIdentityCoverAllBranches()
    {
        var imageDir = Path.Combine(_root, "img");
        Directory.CreateDirectory(imageDir);
        File.WriteAllText(Path.Combine(imageDir, "vmlinux"), "kernel");
        var vmlinuxHash = Sha256Sums.Sha256(Path.Combine(imageDir, "vmlinux"));

        // Missing entry in SHA256SUMS
        File.WriteAllText(Path.Combine(imageDir, "SHA256SUMS"), $"{vmlinuxHash}  vmlinux\n");
        Assert.Contains("does not name initramfs.cpio.gz",
            Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(imageDir)).Message, StringComparison.Ordinal);

        // Missing file on disk
        File.WriteAllText(Path.Combine(imageDir, "SHA256SUMS"), $"{vmlinuxHash}  vmlinux\n{vmlinuxHash}  initramfs.cpio.gz\n");
        Assert.Contains("does not match",
            Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(imageDir)).Message, StringComparison.Ordinal);

        // Valid image
        File.WriteAllText(Path.Combine(imageDir, "initramfs.cpio.gz"), "kernel");
        MicroVMFiles.CheckImage(imageDir);
        var id = MicroVMFiles.IdentityOf(imageDir);
        Assert.Equal(64, id.Length);
    }

    [Fact]
    public void GuestLibcSockaddrVMEqualityCoversAllFields()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var a = new GuestLibc.SockaddrVM { Family = 40, Reserved = 0, Port = 1024, Cid = 3, Zero = 0 };
        var same = new GuestLibc.SockaddrVM { Family = 40, Reserved = 0, Port = 1024, Cid = 3, Zero = 0 };
        Assert.True(a == same);
        Assert.False(a != same);
        Assert.True(a.Equals((object)same));
        Assert.False(a.Equals("not-a-sockaddr"));
        Assert.Equal(a.GetHashCode(), same.GetHashCode());

        Assert.False(a.Equals(a with { Family = 1 }));
        Assert.False(a.Equals(a with { Reserved = 1 }));
        Assert.False(a.Equals(a with { Port = 2048 }));
        Assert.False(a.Equals(a with { Cid = 4 }));
        Assert.False(a.Equals(a with { Zero = 1 }));
    }

    [Fact]
    public Task GuestVsockStreamReadsWritesAndHandlesClosedFdOnLinux() =>
        OperatingSystem.IsLinux() ? GuestVsockStreamLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private async Task GuestVsockStreamLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var acceptTask = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server = await acceptTask;

        // VsockStream takes ownership of the raw fd when closed; detach via SafeHandle or test on a dup'd fd.
        // Here we test error branches on invalid fd (-1) and read/write on server's fd (dispose VsockStream without double-closing server).
        var invalid = new GuestVsockStream(-1);
        Assert.True(invalid.CanRead);
        Assert.False(invalid.CanSeek);
        Assert.True(invalid.CanWrite);
        Assert.Throws<NotSupportedException>(() => invalid.Length);
        Assert.Throws<NotSupportedException>(() => invalid.Position);
        Assert.Throws<NotSupportedException>(() => invalid.Position = 0);
        Assert.Throws<NotSupportedException>(() => invalid.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => invalid.SetLength(0));
        invalid.Flush();
        Assert.Throws<IOException>(() => invalid.Read(new byte[4], 0, 4));
        Assert.Throws<IOException>(() => invalid.Write([1, 2], 0, 2));
        invalid.Dispose();
        invalid.Dispose(); // second dispose hits closing < 0

        using var dupHandle = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept2 = listener.AcceptAsync(ct);
        await dupHandle.ConnectAsync(IPAddress.Loopback, port, ct);
        var peer = await accept2;
        var fd = peer.Handle.ToInt32();
        var vs = new GuestVsockStream(fd);
        try
        {
            vs.Write([], 0, 0);
            await vs.WriteAsync("hello"u8.ToArray(), 0, 5, ct);
            await vs.WriteAsync("!"u8.ToArray().AsMemory(), ct);
            var recv = new byte[6];
            var total = 0;
            while (total < 6)
            {
                total += await dupHandle.ReceiveAsync(recv.AsMemory(total), ct);
            }

            Assert.Equal("hello!", Encoding.ASCII.GetString(recv));

            await dupHandle.SendAsync("world"u8.ToArray(), ct);
            var readBuf = new byte[5];
            var n = await vs.ReadAsync(readBuf.AsMemory(), ct);
            Assert.True(n > 0);
            Assert.StartsWith(Encoding.ASCII.GetString(readBuf, 0, n), "world", StringComparison.Ordinal);
        }
        finally
        {
            // Dispose VsockStream to close fd cleanly; suppress peer's finalizer so fd isn't double-closed.
            vs.Dispose();
            GC.SuppressFinalize(peer);
        }
    }

    [Fact]
    public Task GuestAgentServeAsyncHandlesAllProtocolMessagesOnLinux() =>
        OperatingSystem.IsLinux() ? GuestAgentServeLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private async Task GuestAgentServeLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.NotEmpty(GuestAgent.Version);

        // Find() branches
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(binDir);
        var nonExec = Path.Combine(binDir, "tool");
        File.WriteAllText(nonExec, "#!/bin/sh\n");
        var execFile = Path.Combine(binDir, "runme");
        File.WriteAllText(execFile, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(execFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(execFile, GuestAgent.Find(execFile, binDir));
        Assert.Null(GuestAgent.Find(Path.Combine(binDir, "missing"), binDir));
        Assert.Equal(execFile, GuestAgent.Find("runme", binDir));
        Assert.Null(GuestAgent.Find("tool", binDir));
        Assert.NotNull(GuestAgent.Find("sh", null!));

        var agent = new GuestAgent([new GuestShare("s0", _root, false)]);
        using var off = new ManualResetEventSlim();

        // 1. Hello -> Ready
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            var reply = await GuestProtocol.ReadAsync(client, ct);
            Assert.Equal(GuestMessageKind.Ready, reply!.Value.Kind);
            Assert.Contains(" 2", Encoding.UTF8.GetString(reply.Value.Payload), StringComparison.Ordinal);
            await serve;
        }, ct);

        // 2. PowerOff sets ManualResetEventSlim
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.PowerOff, ReadOnlyMemory<byte>.Empty, ct);
            await serve;
            Assert.True(off.IsSet);
        }, ct);

        // 3. Empty EOF stream, unknown first message & broken stream
        using (var emptyServe = new MemoryStream())
        {
            await agent.ServeAsync(emptyServe, off);
        }

        using (var emptyForward = new MemoryStream())
        {
            await GuestAgent.ForwardAsync(emptyForward, null);
        }

        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Stop, ReadOnlyMemory<byte>.Empty, ct);
            await serve;
        }, ct);

        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await client.WriteAsync(new byte[] { 1, 255, 255, 255, 255 }, ct);
            await serve;
        }, ct);

        // 4. Run error cases: empty args, outside share, missing dir, missing program
        foreach (var bad in new[]
        {
            new GuestRunRequest([], new Dictionary<string, string>(), _root),
            new GuestRunRequest(["sh"], new Dictionary<string, string>(), "/etc"),
            new GuestRunRequest(["sh"], new Dictionary<string, string>(), Path.Combine(_root, "no-such-dir")),
            new GuestRunRequest(["definitely-not-a-program-xyz"], new Dictionary<string, string>(), _root),
        })
        {
            await WithLoopbackPairAsync(async (client, server) =>
            {
                var serve = agent.ServeAsync(server, off);
                await GuestProtocol.WriteAsync(client, GuestMessageKind.Run, GuestProtocol.Encode(bad), ct);
                var reply = await GuestProtocol.ReadAsync(client, ct);
                Assert.Equal(GuestMessageKind.Error, reply!.Value.Kind);
                await serve;
            }, ct);
        }

        // 5. Run real command (stdout + stderr + exit code)
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            var req = new GuestRunRequest(
                ["/bin/sh", "-c", "echo out-line; echo err-line >&2; exit 7"],
                new Dictionary<string, string> { ["PATH"] = GuestAgent.DefaultPath },
                _root);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Run, GuestProtocol.Encode(req), ct);
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var exit = -1;
            while (true)
            {
                var msg = await GuestProtocol.ReadAsync(client, ct);
                if (msg is null)
                {
                    break;
                }

                if (msg.Value.Kind == GuestMessageKind.Output)
                {
                    var text = Encoding.UTF8.GetString(msg.Value.Payload, 1, msg.Value.Payload.Length - 1);
                    if (msg.Value.Payload[0] == 1)
                    {
                        stdout.Append(text);
                    }
                    else
                    {
                        stderr.Append(text);
                    }
                }
                else if (msg.Value.Kind == GuestMessageKind.Exit)
                {
                    exit = GuestProtocol.DecodeStatus(msg.Value.Payload);
                    break;
                }
            }

            Assert.Equal(7, exit);
            Assert.Contains("out-line", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("err-line", stderr.ToString(), StringComparison.Ordinal);
            await serve;
        }, ct);

        // 6. Open interactive command (Input + CloseInput -> Output + Exit)
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            var req = new GuestRunRequest(["/bin/cat"], new Dictionary<string, string> { ["PATH"] = GuestAgent.DefaultPath }, _root);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Open, GuestProtocol.Encode(req), ct);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Input, "ping\n"u8.ToArray(), ct);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.CloseInput, ReadOnlyMemory<byte>.Empty, ct);
            var stdout = new StringBuilder();
            var exit = -1;
            while (true)
            {
                var msg = await GuestProtocol.ReadAsync(client, ct);
                if (msg is null)
                {
                    break;
                }

                if (msg.Value.Kind == GuestMessageKind.Output)
                {
                    stdout.Append(Encoding.UTF8.GetString(msg.Value.Payload, 1, msg.Value.Payload.Length - 1));
                }
                else if (msg.Value.Kind == GuestMessageKind.Exit)
                {
                    exit = GuestProtocol.DecodeStatus(msg.Value.Payload);
                    break;
                }
            }

            Assert.Equal(0, exit);
            Assert.Equal("ping\n", stdout.ToString());
            await serve;
        }, ct);

        // 7. ForwardAsync direct edge cases (closed input IOException, CloseInput, Stop)
        using (var from = new MemoryStream())
        {
            await GuestProtocol.WriteAsync(from, GuestMessageKind.Input, "x"u8.ToArray(), ct);
            await GuestProtocol.WriteAsync(from, GuestMessageKind.CloseInput, ReadOnlyMemory<byte>.Empty, ct);
            await GuestProtocol.WriteAsync(from, GuestMessageKind.Stop, ReadOnlyMemory<byte>.Empty, ct);
            from.Position = 0;
            using var throwingInput = new ThrowingWriteStream();
            await GuestAgent.ForwardAsync(from, throwingInput);
        }
    }

    [Fact]
    public Task SandboxFullLifecycleAndErrorPathsOverFakeMonitorOnLinux() =>
        OperatingSystem.IsLinux() ? SandboxLifecycleLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private async Task SandboxLifecycleLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var shareDir = Path.Combine(_root, "share");
        Directory.CreateDirectory(shareDir);

        // Fake virtiofsd script: creates --socket-path file and sleeps.
        var virtiofsd = WriteScript("fake-virtiofsd.sh", """
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                --socket-path=*) touch "${arg#--socket-path=}" ;;
              esac
            done
            sleep 30
            """);

        // 1. Failing virtiofsd exits early -> WaitForAsync throws MicroVMException.
        var badVirtiofsd = WriteScript("bad-virtiofsd.sh", "#!/bin/sh\nexit 9\n");
        var dummyMonitor = WriteScript("dummy-monitor.sh", "#!/bin/sh\nexit 0\n");
        await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", dummyMonitor, badVirtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));

        // 2. Failing monitor exits early with stderr and console log -> WaitUntilReadyAsync throws with ConsoleTail.
        var badMonitor = WriteScript("bad-monitor.sh", """
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                file=*) echo "kernel panic line" > "${arg#file=}" ;;
              esac
            done
            echo "monitor err" >&2
            exit 3
            """);
        var monErr = await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", badMonitor, virtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));
        Assert.Contains("Cloud Hypervisor ended with 3", monErr.Message, StringComparison.Ordinal);
        Assert.Contains("kernel panic line", monErr.Message, StringComparison.Ordinal);

        // 2b. Failing monitor with no console.log -> ConsoleTail handles missing file cleanly.
        var badMonitorNoConsole = WriteScript("bad-monitor-noconsole.sh", "#!/bin/sh\necho 'no log' >&2\nexit 4\n");
        var monErr2 = await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", badMonitorNoConsole, virtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));
        Assert.Contains("Cloud Hypervisor ended with 4", monErr2.Message, StringComparison.Ordinal);

        // 3. Full fake monitor + in-process Unix domain socket server driving Ready (v2), RunAsync, OpenAsync, DisposeAsync.
        var vsockPathFile = Path.Combine(_root, "vsock-path.txt");
        var powerOffFile = Path.Combine(_root, "poweroff.flag");
        var fakeMonitor = WriteScript("fake-monitor.sh", $$"""
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                cid=3,socket=*) printf '%s' "${arg#cid=3,socket=}" > "{{vsockPathFile}}" ;;
                file=*) echo "boot ok" > "${arg#file=}" ;;
              esac
            done
            while [ ! -f "{{powerOffFile}}" ]; do sleep 0.05; done
            """);

        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var mode = "v2";
        var runMode = "ok";
        var openMode = "ok";
        var powerOffSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            while (!File.Exists(vsockPathFile) || new FileInfo(vsockPathFile).Length == 0)
            {
                await Task.Delay(20, serverCts.Token);
            }

            var sockPath = File.ReadAllText(vsockPathFile).Trim();
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(sockPath));
            listener.Listen(16);
            var connectAttempt = 0;
            while (!serverCts.IsCancellationRequested)
            {
                Socket conn;
                try
                {
                    conn = await listener.AcceptAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var attempt = Interlocked.Increment(ref connectAttempt);
                _ = Task.Run(async () =>
                {
                    using (conn)
                    await using (var ns = new NetworkStream(conn, ownsSocket: false))
                    {
                        // Read CONNECT 1024\n
                        var line = new List<byte>();
                        var b = new byte[1];
                        while (await ns.ReadAsync(b, serverCts.Token) == 1 && b[0] != '\n')
                        {
                            line.Add(b[0]);
                        }

                        if (attempt == 1)
                        {
                            // Close immediately during CONNECT to hit ReceiveAsync == 0 branch.
                            return;
                        }

                        if (attempt == 2)
                        {
                            // Reject handshake to exercise ConnectAsync non-OK + WaitUntilReadyAsync retry.
                            await ns.WriteAsync("ERR\n"u8.ToArray(), serverCts.Token);
                            return;
                        }

                        await ns.WriteAsync("OK 1024\n"u8.ToArray(), serverCts.Token);
                        var msg = await MicroVMProtocol.ReadAsync(ns, serverCts.Token);
                        switch (msg?.Kind)
                        {
                            case MessageKind.Hello:
                                if (attempt == 3)
                                {
                                    // Non-Ready reply to Hello exercises WaitUntilReadyAsync non-Ready retry.
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "warming up"u8.ToArray(), serverCts.Token);
                                    break;
                                }

                                var ready = mode == "v1" ? "0.6.0" : MicroVMProtocol.ReadyText("0.8.0");
                                await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, Encoding.UTF8.GetBytes(ready), serverCts.Token);
                                break;
                            case MessageKind.Run:
                                if (runMode == "ok")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[1, .. "out"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "err"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Exit, MicroVMProtocol.EncodeStatus(0), serverCts.Token);
                                }
                                else if (runMode == "error")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "bad cmd"u8.ToArray(), serverCts.Token);
                                }
                                else if (runMode == "unexpected")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "x"u8.ToArray(), serverCts.Token);
                                }

                                // runMode == "eof" simply closes socket
                                break;
                            case MessageKind.Open:
                                if (openMode == "ok")
                                {
                                    var inp = await MicroVMProtocol.ReadAsync(ns, serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[1, .. inp!.Value.Payload], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "part"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "-line\n"u8], serverCts.Token);
                                    _ = await MicroVMProtocol.ReadAsync(ns, serverCts.Token); // CloseInput
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Exit, MicroVMProtocol.EncodeStatus(0), serverCts.Token);
                                }
                                else if (openMode == "error")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "open failed"u8.ToArray(), serverCts.Token);
                                }
                                else if (openMode == "unexpected")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "x"u8.ToArray(), serverCts.Token);
                                }

                                break;
                            case MessageKind.PowerOff:
                                File.WriteAllText(powerOffFile, "1");
                                powerOffSeen.TrySetResult();
                                break;
                        }
                    }
                }, serverCts.Token);
            }
        }, serverCts.Token);

        try
        {
            await using var sandbox = await Sandbox.StartAsync(
                new MicroVMFiles("vmlinux", "initramfs", fakeMonitor, virtiofsd),
                [new SharedDirectory(shareDir, false)],
                new MicroVMSize(256, 1),
                ct);

            // RunAsync: ok, error, unexpected, eof
            using (var o = new MemoryStream())
            using (var e = new MemoryStream())
            {
                Assert.Equal(0, await sandbox.RunAsync(["echo"], shareDir, o, e, ct));
                Assert.Equal("out", Encoding.UTF8.GetString(o.ToArray()));
                Assert.Equal("err", Encoding.UTF8.GetString(e.ToArray()));
            }

            runMode = "error";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            runMode = "unexpected";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            runMode = "eof";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            // OpenAsync: ok, error, unexpected, eof
            await using (var session = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await session.Input.WriteAsync("hello"u8.ToArray(), ct);
                var buf = new byte[5];
                Assert.Equal(5, await session.Output.ReadAsync(buf, ct));
                Assert.Equal("hello", Encoding.ASCII.GetString(buf));
                await session.DisposeAsync();
                Assert.Contains("part-line", session.Diagnostics, StringComparison.Ordinal);
            }

            openMode = "error";
            await using (var errSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => errSession.Exited);
            }

            openMode = "unexpected";
            await using (var unexpSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => unexpSession.Exited);
            }

            openMode = "eof";
            await using (var eofSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => eofSession.Exited);
            }
        }
        finally
        {
            await serverCts.CancelAsync();
            await serverTask;
        }

        // 4. Protocol-1 guest rejects OpenAsync (_protocol < 2).
        var vsockV1File = Path.Combine(_root, "vsock-v1.txt");
        var powerOffV1File = Path.Combine(_root, "poweroff-v1.flag");
        var fakeMonitorV1 = WriteScript("fake-monitor-v1.sh", $$"""
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                cid=3,socket=*) printf '%s' "${arg#cid=3,socket=}" > "{{vsockV1File}}" ;;
              esac
            done
            while [ ! -f "{{powerOffV1File}}" ]; do sleep 0.05; done
            """);

        using var v1Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var v1ServerTask = Task.Run(async () =>
        {
            while (!File.Exists(vsockV1File) || new FileInfo(vsockV1File).Length == 0)
            {
                await Task.Delay(20, v1Cts.Token);
            }

            var sockPath = File.ReadAllText(vsockV1File).Trim();
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(sockPath));
            listener.Listen(4);
            while (!v1Cts.IsCancellationRequested)
            {
                Socket conn;
                try
                {
                    conn = await listener.AcceptAsync(v1Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                using (conn)
                await using (var ns = new NetworkStream(conn, ownsSocket: false))
                {
                    var b = new byte[1];
                    while (await ns.ReadAsync(b, v1Cts.Token) == 1 && b[0] != '\n')
                    {
                    }

                    await ns.WriteAsync("OK 1024\n"u8.ToArray(), v1Cts.Token);
                    var msg = await MicroVMProtocol.ReadAsync(ns, v1Cts.Token);
                    if (msg?.Kind == MessageKind.Hello)
                    {
                        await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "0.6.0"u8.ToArray(), v1Cts.Token);
                    }
                    else if (msg?.Kind == MessageKind.PowerOff)
                    {
                        File.WriteAllText(powerOffV1File, "1");
                        break;
                    }
                }
            }
        }, v1Cts.Token);

        try
        {
            await using var v1Sandbox = await Sandbox.StartAsync(
                new MicroVMFiles("vmlinux", "initramfs", fakeMonitorV1, virtiofsd),
                [new SharedDirectory(shareDir, true)],
                new MicroVMSize(256, 1),
                ct);
            await Assert.ThrowsAsync<MicroVMException>(() => v1Sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct));
        }
        finally
        {
            await v1Cts.CancelAsync();
            await v1ServerTask;
        }
    }

    [Fact]
    public async Task MicroVMFilesFindAsyncAndCloudHypervisorBackendOnLinux()
    {
        if (!OperatingSystem.IsLinux()
            || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64
            || !File.Exists("/dev/kvm"))
        {
            return;
        }

        await RunMicroVMFilesFindAsyncLinuxAsync();
    }

    [SupportedOSPlatform("linux")]
    private async Task RunMicroVMFilesFindAsyncLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var origXdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        var origImg = Environment.GetEnvironmentVariable("TAZEL_MICROVM_IMAGE");
        var origMon = Environment.GetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR");
        var origFs = Environment.GetEnvironmentVariable("TAZEL_VIRTIOFSD");

        try
        {
            var imgDir = Path.Combine(_root, "valid-img");
            Directory.CreateDirectory(imgDir);
            var kernel = Path.Combine(imgDir, "vmlinux");
            var initrd = Path.Combine(imgDir, "initramfs.cpio.gz");
            File.WriteAllText(kernel, "k");
            File.WriteAllText(initrd, "i");
            File.WriteAllText(
                Path.Combine(imgDir, "SHA256SUMS"),
                $"{Sha256Sums.Sha256(kernel)}  vmlinux\n{Sha256Sums.Sha256(initrd)}  initramfs.cpio.gz\n");

            var dummyMon = WriteScript("dummy-ch.sh", "#!/bin/sh\nexit 0\n");
            var dummyFs = WriteScript("dummy-fsd.sh", "#!/bin/sh\nexit 0\n");
            var xdgRoot = Path.Combine(_root, "xdg-cache");

            // 1. All env overrides set.
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", xdgRoot);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", imgDir);
            Environment.SetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR", dummyMon);
            Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", dummyFs);

            var found1 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(kernel, found1.Kernel);
            Assert.Equal(initrd, found1.Initramfs);
            Assert.Equal(dummyMon, found1.Monitor);
            Assert.Equal(dummyFs, found1.Virtiofsd);
            Assert.NotEmpty(found1.Identity);

            // CloudHypervisorBackend.GuestIdentityAsync called twice -> exercises both null and cached _files branches.
            var chBackend = new CloudHypervisorBackend { Status = _ => { } };
            var id1 = await chBackend.GuestIdentityAsync(ct);
            var id2 = await chBackend.GuestIdentityAsync(ct);
            Assert.Equal(found1.Identity, id1);
            Assert.Equal(id1, id2);

            // 2. XDG_CACHE_HOME unset -> falls back to ~/.cache/tazel.
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", null);
            var found2 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(found1.Identity, found2.Identity);

            // 3. TAZEL_MICROVM_IMAGE unset with pre-cached image in XDG_CACHE_HOME + TAZEL_VIRTIOFSD unset (host discovery).
            var cachedImg = Path.Combine(xdgRoot, "tazel", "microvm", "0.8.0");
            Directory.CreateDirectory(cachedImg);
            File.Copy(kernel, Path.Combine(cachedImg, "vmlinux"), overwrite: true);
            File.Copy(initrd, Path.Combine(cachedImg, "initramfs.cpio.gz"), overwrite: true);
            File.Copy(Path.Combine(imgDir, "SHA256SUMS"), Path.Combine(cachedImg, "SHA256SUMS"), overwrite: true);

            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", xdgRoot);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", null);
            var hasHostVirtiofsd = File.Exists("/usr/libexec/virtiofsd")
                || File.Exists("/usr/lib/virtiofsd")
                || File.Exists("/usr/lib/qemu/virtiofsd");
            if (hasHostVirtiofsd)
            {
                Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", null);
            }

            var found3 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(Path.Combine(cachedImg, "vmlinux"), found3.Kernel);
            Assert.Equal(found1.Identity, found3.Identity);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", origXdg);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", origImg);
            Environment.SetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR", origMon);
            Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", origFs);
        }
    }

    private string WriteScript(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static async Task WithLoopbackPairAsync(Func<NetworkStream, NetworkStream, Task> action, CancellationToken ct)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server = await accept;
        using var clientStream = new NetworkStream(client, ownsSocket: false);
        using var serverStream = new NetworkStream(server, ownsSocket: false);
        await action(clientStream, serverStream);
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("broken pipe");
    }

    private sealed class FakeBackend(MicroVmCapabilities capabilities) : IMicroVmBackend
    {
        public string Name => "fake";
        public string? Unavailable() => null;
        public MicroVmCapabilities GetCapabilities() => capabilities;
        public Task<string> GuestIdentityAsync(CancellationToken cancel) => Task.FromResult("id");
        public Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel) =>
            throw new NotSupportedException();
    }

    private sealed class FakeInstance(IGuestSession session) : MicroVmInstance
    {
        public override string GuestIdentity => "id";
        public override Task<int> RunAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
            CancellationToken cancel) => Task.FromResult(0);
        public override Task<IGuestSession> OpenAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel) =>
            Task.FromResult(session);
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeGuestSession(Task<int> exited) : IGuestSession
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public Task<int> Exited { get; } = exited;
        public string Diagnostics => "diag";
        public void Kill() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
