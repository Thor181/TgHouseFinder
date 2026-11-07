using TgHouseFinder.Telegram;
using TL;

namespace TgHouseFinder.Tests;

public class UserbotHelpersTests
{
    [Fact]
    public void ConvertsPeersToBotApiIds()
    {
        Assert.Equal(-1001234567890, UserbotService.ToBotApiId(new PeerChannel { channel_id = 1234567890 }));
        Assert.Equal(-42, UserbotService.ToBotApiId(new PeerChat { chat_id = 42 }));
        Assert.Null(UserbotService.ToBotApiId(new PeerUser { user_id = 1 }));
    }

    [Fact]
    public void SupergroupUpdatesAreHandledAsNewMessages() =>
        // Supergroup/channel messages arrive as UpdateNewChannelMessage; OnUpdate matches on UpdateNewMessage.
        Assert.True(typeof(UpdateNewChannelMessage).IsAssignableTo(typeof(UpdateNewMessage)));

    [Fact]
    public void BuildsMessageLinks()
    {
        Assert.Equal("https://t.me/arenda/15", UserbotService.BuildLink(new PeerChannel { channel_id = 5 }, "arenda", 15));
        Assert.Equal("https://t.me/c/5/15", UserbotService.BuildLink(new PeerChannel { channel_id = 5 }, null, 15));
        Assert.Null(UserbotService.BuildLink(new PeerChat { chat_id = 5 }, null, 15));
    }
}
