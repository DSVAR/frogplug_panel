using FrogPlug.Server.Services;
namespace FrogPlug.Tests;
public class ChannelMonitorTests
{
    static ChannelRow Main => new(3,27430,false,"ok",1,55,1,0,0);
    static ChannelRow Spare => Main with {Reserve=true,Active=0,Port=31343};
    [Fact] public void BackupHasPriorityOverWarnings()
    {
        Assert.Equal("Норма",ChannelMonitor.NodeStatus([Main,Spare]));
        Assert.Equal("Деградация",ChannelMonitor.NodeStatus([Main with {State="slow"},Spare]));
        Assert.Equal("Работает резерв",ChannelMonitor.NodeStatus([Main,Spare with {Active=1}]));
        Assert.Equal("Нет связи",ChannelMonitor.NodeStatus([Main with {State="down"},Spare with {State="down"}]));
    }
    [Fact] public void AlertsDoNotRepeatAndRequireRecovery()
    {
        var monitor=new ChannelMonitor(null!,null!);
        Assert.Null(monitor.Transition(3,"Деградация"));
        Assert.Null(monitor.Transition(3,"Деградация"));
        Assert.NotNull(monitor.Transition(3,"Деградация"));
        Assert.Null(monitor.Transition(3,"Деградация"));
        Assert.NotNull(monitor.Transition(3,"Работает резерв"));
        Assert.Null(monitor.Transition(3,"Норма"));
        Assert.Null(monitor.Transition(3,"Норма"));
        Assert.NotNull(monitor.Transition(3,"Норма"));
    }
}
