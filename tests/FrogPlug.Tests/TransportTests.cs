extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using FrogPlug.Transports;

namespace FrogPlug.Tests;

public class TransportTests
{
    [Fact]
    public void IsolatedMissDoesNotSwitchAndSharedOutageHasNoWinner()
    {
        var policy = new TransportPolicy();
        int[] ok = [90,100,95], down=[-1,-1,-1];
        policy.Update(60,ok,ok);
        policy.Update(120,ok,ok);
        policy.Update(180,[-1,100,95],[-1,110,100]);
        policy.Update(240,ok,ok);
        for (int i=0;i<20;i++) policy.Update(300+i*60,down,down);
        Assert.Equal(0,policy.Switches);
    }

    [Fact]
    public void ThreeFailuresSelectHealthyExitAndNoImmediateReturn()
    {
        var policy=new TransportPolicy();
        int[] partial=[-1,150,90];
        for(int i=1;i<=2;i++) Assert.Equal(0,policy.Update(i*60,partial,partial)[0]);
        Assert.Equal(2,policy.Update(180,partial,partial)[0]);
        for(int i=4;i<=10;i++) Assert.Equal(2,policy.Update(i*60,[30,100,100],[30,100,100])[0]);
        Assert.Equal(1,policy.Switches);
    }

    [Fact]
    public void RequiresSustainedAdvantageAndEnoughSamples()
    {
        var p=new TransportPolicy();
        int[] a=[170,155,100];
        for(int i=1;i<19;i++) Assert.Equal(0,p.Update(60*i,a,a)[0]);
        Assert.Equal(2,p.Update(1140,a,a)[0]);
        Assert.Equal(19,TransportPolicy.P95(Enumerable.Range(1,20)));
    }

    [Fact]
    public void LocalRouteCannotInjectUnknownBackend()
    {
        int[] order=[12345,20003,20001,20001];
        var pool=new LoopbackPool([(20001,false),(20003,false)],preference:()=>order);
        var g=pool.Start(20003);
        pool.Start(20001);
        Assert.Equal(new[]{20003,20001},pool.RankedPorts());
        pool.Stop(g);
        Assert.Equal(new[]{20001},pool.RankedPorts());
    }

    [Fact]
    public void TrialControlsHaveExpiryAndCannotChangeNodeOrCampaign()
    {
        var cmd=new TrialCommand(1,3,2,100,200);
        Assert.True(cmd.Valid(3,100,1099));
        Assert.False(cmd.Valid(3,100,1100));
        Assert.False(cmd.Valid(4,100,500));
        Assert.False(cmd.Valid(3,200,500));
        Assert.False(cmd.Valid(3,100,199));
        Assert.False((cmd with {Kind=3}).Valid(3,100,210));
    }
}
