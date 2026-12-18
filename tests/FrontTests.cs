using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        sealed class FixtureEvidence : IFrontEvidence
        {
            internal int[] Owners = { 101 };
            internal FrontProof Proof = VerifiedService();
            internal int PeerPid = 101;
            internal int Inspections, Peers;
            internal Action OnPeer;
            public int[] Listeners(int port) { return Owners; }
            public FrontProof Inspect(int pid) { Inspections++; return Proof; }
            public int Peer(IPEndPoint server, IPEndPoint client) { Peers++; if (OnPeer != null) OnPeer(); return PeerPid; }
        }

        static FrontProof VerifiedService()
        {
            return new FrontProof { Pid = 101, Parent = 10, Born = 300, Session = 0, Name = "verge-mihomo.exe",
                Source = "kernel_nt_image", ImageStage = "open_process", ImageError = 5, ImageKnown = true,
                ServicePid = 10, ServiceBorn = 100, ServiceRunning = true, ServiceTopology = true,
                ServiceImageMatches = true, KernelImageMatches = true };
        }

        static async Task FrontIdentityCases()
        {
            var evidence = new FixtureEvidence();
            var front = new FrontProxy(evidence);
            Require(front.Inspect(7897).Verdict == FrontVerdict.Verified, "kernel_alternate_path");
            evidence.Proof = new FrontProof { Pid = 101, Born = 300, Session = 2, Name = "mihomo.exe", ImageKnown = true, UserImageMatches = true };
            Require(front.Inspect(7897).Verdict == FrontVerdict.Verified, "frontend_install");
            evidence.Proof.UserImageMatches = false;
            Require(front.Inspect(7897).Verdict == FrontVerdict.Rejected, "same_name_only");
            evidence.Proof = VerifiedService();
            evidence.Proof.ServiceRunning = false;
            Require(front.Inspect(7897).Verdict == FrontVerdict.Rejected, "service_stopped");
            evidence.Proof = VerifiedService();
            evidence.Proof.ImageKnown = false;
            Require(front.Inspect(7897).Verdict == FrontVerdict.Indeterminate, "topology_only");
            evidence.Proof = VerifiedService();
            evidence.Proof.KernelImageMatches = false;
            Require(front.Inspect(7897).Verdict == FrontVerdict.Rejected, "path_conflict");
            evidence.Proof = VerifiedService();
            using (var fixture = new Fixture())
            using (var connection = new TcpClient())
            {
                await fixture.Dial(connection, "", 0);
                var snapshot = front.Verify(fixture.Port);
                await front.VerifyConnected(connection, snapshot, None);
                evidence.Proof = VerifiedService();
                evidence.Proof.Born++;
                await Expect(Fault.FrontOwner, () => front.VerifyConnected(connection, snapshot, None));
                evidence.Proof = VerifiedService();
                evidence.PeerPid = 202;
                await Expect(Fault.FrontOwner, () => front.VerifyConnected(connection, snapshot, None));
                evidence.PeerPid = 101;
                evidence.Owners = new[] { 101, 202 };
                await Expect(Fault.FrontOwner, () => front.VerifyConnected(connection, snapshot, None));
            }
            Require(FrontDiscovery.ParseMixedPort("mixed-port: 7900 # fixture") == 7900 &&
                FrontDiscovery.ParseMixedPort("  port: 7874") == 0, "mixed_only");
            Require(FrontDiscovery.Merge(new[] { 7897 }, 7900).Conflict &&
                FrontDiscovery.Merge(new[] { 7900 }, 7900).Port == 7900, "discovery_conflict");
        }
    }
}
