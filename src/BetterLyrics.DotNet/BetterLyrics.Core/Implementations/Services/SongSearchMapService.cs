using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Entities;
using LiteDB;
using Microsoft.Extensions.Logging;

namespace BetterLyrics.Core.Implementations.Services;

/// <summary>
/// Singleton Service
/// </summary>
public class SongSearchMapService : ISongSearchMapService
{
    private readonly IDatabaseService _databaseService;
    private readonly ILogger<SongSearchMapService> _logger;

    public SongSearchMapService(IDatabaseService databaseService, ILogger<SongSearchMapService> logger)
    {
        _databaseService = databaseService;
        _logger = logger;

        var col = _databaseService.SongSearchMapDb.GetCollection<MappedSongSearchQuery>("songSearchMap");

        try
        {
            col.DropIndex("OriginalTitle");
            col.DropIndex("OriginalArtist");
            col.DropIndex("OriginalAlbum");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to drop legacy song search map indexes.");
        }
    }

    private ILiteCollection<MappedSongSearchQuery> GetCollection()
    {
        return _databaseService.SongSearchMapDb.GetCollection<MappedSongSearchQuery>("songSearchMap");
    }

    public Task SaveMappingAsync(MappedSongSearchQuery mapping)
    {
        var col = GetCollection();

        var existing = Find(mapping.OriginalTitle, mapping.OriginalArtist, mapping.OriginalAlbum, mapping.LyricsIdentity);

        if (existing != null)
        {
            existing.LyricsIdentity = mapping.LyricsIdentity;
            existing.OfflineIdentity = mapping.OfflineIdentity;
            existing.MappedTitle = mapping.MappedTitle;
            existing.MappedArtist = mapping.MappedArtist;
            existing.MappedAlbum = mapping.MappedAlbum;

            existing.IsMarkedAsPureMusic = mapping.IsMarkedAsPureMusic;
            existing.LyricsSearchProvider = mapping.LyricsSearchProvider;
            existing.ManualLyrics = mapping.ManualLyrics;
            existing.MyGoOverrideSaved = mapping.MyGoOverrideSaved;

            col.Update(existing);
            _logger.LogDebug("Updated song search mapping: {OriginalTitle} - {OriginalArtist} -> {MappedTitle} - {MappedArtist}.",
                existing.OriginalTitle, existing.OriginalArtist, existing.MappedTitle, existing.MappedArtist);
        }
        else
        {
            var newItem = (MappedSongSearchQuery)mapping.Clone();
            col.Insert(newItem);
            _logger.LogDebug("Created song search mapping: {OriginalTitle} - {OriginalArtist} -> {MappedTitle} - {MappedArtist}.",
                newItem.OriginalTitle, newItem.OriginalArtist, newItem.MappedTitle, newItem.MappedArtist);
        }

        return Task.CompletedTask;
    }

    private MappedSongSearchQuery? Find(string title, string artist, string album, string? identity, bool offline = false)
    {
        var candidates = GetCollection().Find(x => x.OriginalTitle == title && x.OriginalArtist == artist &&
            x.OriginalAlbum == album).ToList();
        var exact = candidates.FirstOrDefault(x => x.LyricsIdentity == identity);
        if (exact != null) return exact;
        // 兼容旧记录；断网重开且拿不到歌曲 ID 时，只有唯一的对应备份才可使用。
        if (candidates.Count != 1) return null;
        var only = candidates[0];
        return only.LyricsIdentity == null || offline && only.OfflineIdentity == identity ? only : null;
    }

    public Task<MappedSongSearchQuery?> TryGetMappingAsync(SongInfo songInfo, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Find(songInfo.Title, songInfo.Artist, songInfo.Album, songInfo.LyricsIdentity(),
            songInfo.MyGoKey == null && Helpers.PlayerIdHelper.IsOhMyGoMusic(songInfo.PlayerId)));
    }

    public async Task<(string Title, string Artist, string Album)> GetMappingAsync(SongInfo songInfo,
        CancellationToken token = default)
    {
        var mappedTitle = songInfo.Title;
        var mappedArtist = songInfo.Artist;
        var mappedAlbum = songInfo.Album;

        var mapped = await TryGetMappingAsync(songInfo, token);

        if (mapped != null)
        {
            mappedTitle = mapped.MappedTitle;
            mappedArtist = mapped.MappedArtist;
            mappedAlbum = mapped.MappedAlbum;
        }

        return (mappedTitle, mappedArtist, mappedAlbum);
    }

    public Task DeleteMappingAsync(MappedSongSearchQuery mapping)
    {
        var col = GetCollection();

        var target = Find(mapping.OriginalTitle, mapping.OriginalArtist, mapping.OriginalAlbum, mapping.LyricsIdentity);

        if (target != null)
        {
            col.Delete(target.Id);
            _logger.LogDebug("Deleted song search mapping: {OriginalTitle} - {OriginalArtist}.",
                mapping.OriginalTitle, mapping.OriginalArtist);
        }

        return Task.CompletedTask;
    }
}
