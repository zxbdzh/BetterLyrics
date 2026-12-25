using BetterLyrics.Core.Models;
using CommunityToolkit.Mvvm.Messaging.Messages;

namespace BetterLyrics.Core.Messages.Playback;

public sealed class CurrentSongInfoChangedMessage(SongInfo value) : ValueChangedMessage<SongInfo>(value);

// 同名曲目可能只变更联动来源，不能重置播放画布。
public sealed class LyricsIdentityChangedMessage { }

