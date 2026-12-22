extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using Xunit;

public class LivePolicyTests
{
    [Fact]
    public void FallbackAndDelayedRecovery()
    {
        var p=new LivePolicy();
        Assert.Equal(0,p.Update(0,null,80,90)[0]);
        Assert.Equal(1,p.Update(5,null,80,90)[0]);
        Assert.Equal(1,p.Update(10,null,null,null)[0]);
        p.Update(15,null,null,90);
        Assert.Equal(2,p.Update(20,null,null,90)[0]);
        for(int s=25;s<40;s+=5) Assert.Equal(2,p.Update(s,70,80,90)[0]);
        Assert.Equal(0,p.Update(40,70,80,90)[0]);
    }

    [Fact]
    public void SharedSlownessDoesNotSwitch()
    {
        var p=new LivePolicy();
        for(int i=0;i<5;i++) Assert.Equal(0,p.Update(i,1500,1600,1300)[0]);
        for(int i=5;i<8;i++) p.Update(i,1500,100,120);
        Assert.Equal(1,p.Update(8,1500,100,120)[0]);
    }
}
