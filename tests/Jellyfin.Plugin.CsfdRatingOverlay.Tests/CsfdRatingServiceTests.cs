using System.Net;
using System.Net.Http;
using Jellyfin.Plugin.CsfdRatingOverlay.Cache;
using Jellyfin.Plugin.CsfdRatingOverlay.Client;
using Jellyfin.Plugin.CsfdRatingOverlay.Configuration;
using Jellyfin.Plugin.CsfdRatingOverlay.Models;
using Jellyfin.Plugin.CsfdRatingOverlay.Queue;
using Jellyfin.Plugin.CsfdRatingOverlay.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.CsfdRatingOverlay.Tests;

[Collection("PluginSerial")]
public class CsfdRatingServiceTests
{
    [Fact]
    public async Task ManualMatchAsync_NormalizesId_UpdatesItemAndInvalidatesClientCache()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                NativeRatingTarget = NativeRatingTarget.Both,
                ClientCacheVersion = 0
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Example Movie",
                ProductionYear = 2024,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);
            var queue = new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance);
            var client = CreateClientReturningPercent(63);

            var sut = new CsfdRatingService(
                libraryManager.Object,
                cacheStore,
                queue,
                client,
                NullLogger<CsfdRatingService>.Instance);

            await sut.ManualMatchAsync(itemId.ToString("N"), "9499", CancellationToken.None);

            var entry = await cacheStore.GetAsync(itemId.ToString(), CancellationToken.None);

            Assert.NotNull(entry);
            Assert.Equal(itemId.ToString(), entry!.ItemId);
            Assert.Equal("9499", entry.CsfdId);
            Assert.Equal(63, entry.Percent);
            Assert.True(movie.UpdateCalled);
            Assert.Equal(ItemUpdateType.MetadataEdit, movie.LastUpdateType);
            Assert.Equal("9499", movie.ProviderIds["Csfd"]);
            Assert.NotNull(movie.CommunityRating);
            Assert.NotNull(movie.CriticRating);
            Assert.True(Math.Abs(movie.CommunityRating!.Value - 6.3f) < 0.001f);
            Assert.True(Math.Abs(movie.CriticRating!.Value - 63f) < 0.001f);
            Assert.True(plugin.Configuration.ClientCacheVersion > 0);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static Plugin CreatePlugin(string tempRoot)
    {
        var appPaths = CreateAppPathsMock(tempRoot);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer.Setup(x => x.SerializeToFile(It.IsAny<object>(), It.IsAny<string>()));
        xmlSerializer.Setup(x => x.SerializeToStream(It.IsAny<object>(), It.IsAny<Stream>()));
        xmlSerializer.Setup(x => x.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>())).Returns((Type _, string _) => null!);
        xmlSerializer.Setup(x => x.DeserializeFromStream(It.IsAny<Type>(), It.IsAny<Stream>())).Returns((Type _, Stream _) => null!);
        xmlSerializer.Setup(x => x.DeserializeFromBytes(It.IsAny<Type>(), It.IsAny<byte[]>())).Returns((Type _, byte[] _) => null!);

        return new Plugin(appPaths.Object, xmlSerializer.Object);
    }

    private static Mock<IApplicationPaths> CreateAppPathsMock(string tempRoot)
    {
        Directory.CreateDirectory(tempRoot);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.SetupGet(x => x.ProgramDataPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.DataPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.WebPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.ProgramSystemPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.ImageCachePath).Returns(tempRoot);
        appPaths.SetupGet(x => x.PluginsPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.PluginConfigurationsPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.LogDirectoryPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.ConfigurationDirectoryPath).Returns(tempRoot);
        appPaths.SetupGet(x => x.SystemConfigurationFilePath).Returns(Path.Combine(tempRoot, "system.xml"));
        appPaths.SetupGet(x => x.CachePath).Returns(tempRoot);
        appPaths.SetupGet(x => x.TempDirectory).Returns(tempRoot);
        appPaths.SetupGet(x => x.VirtualDataPath).Returns(tempRoot);
        return appPaths;
    }

    [Fact]
    public async Task ManualMatchAsync_NoRating_SavesResolvedNoRatingWithCsfdId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                NativeRatingTarget = NativeRatingTarget.Both,
                ClientCacheVersion = 0
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Unreleased Movie",
                ProductionYear = 2027,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);
            var queue = new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance);
            var client = CreateClientReturningNoRating();

            var sut = new CsfdRatingService(
                libraryManager.Object,
                cacheStore,
                queue,
                client,
                NullLogger<CsfdRatingService>.Instance);

            await sut.ManualMatchAsync(itemId.ToString("N"), "999999", CancellationToken.None);

            var entry = await cacheStore.GetAsync(itemId.ToString(), CancellationToken.None);

            Assert.NotNull(entry);
            Assert.Equal(CsfdCacheEntryStatus.ResolvedNoRating, entry!.Status);
            Assert.Equal("999999", entry.CsfdId);
            Assert.Null(entry.Percent);
            Assert.Null(entry.Stars);
            Assert.Null(entry.DisplayText);
            Assert.NotNull(entry.RetryAfterUtc);
            Assert.True(movie.UpdateCalled);
            Assert.Equal("999999", movie.ProviderIds["Csfd"]);
            Assert.Null(movie.CommunityRating);
            Assert.Null(movie.CriticRating);
            Assert.True(plugin.Configuration.ClientCacheVersion > 0);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ManualMatchAsync_NoRating_ClearsStaleNativeRatings()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                NativeRatingTarget = NativeRatingTarget.Both,
                ClientCacheVersion = 0
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Previously Rated Movie",
                ProductionYear = 2024,
                ProviderIds = new Dictionary<string, string> { { "Csfd", "old-id" } },
                CommunityRating = 7.5f,
                CriticRating = 75f
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);
            var queue = new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance);
            var client = CreateClientReturningNoRating();

            var sut = new CsfdRatingService(
                libraryManager.Object,
                cacheStore,
                queue,
                client,
                NullLogger<CsfdRatingService>.Instance);

            await sut.ManualMatchAsync(itemId.ToString("N"), "999999", CancellationToken.None);

            // CSFD ID should be updated
            Assert.Equal("999999", movie.ProviderIds["Csfd"]);

            // Stale ratings should be cleared
            Assert.Null(movie.CommunityRating);
            Assert.Null(movie.CriticRating);
            Assert.True(movie.UpdateCalled);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FetchProcessor_Resolved_PersistsProviderIdAndRating()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                Enabled = true,
                NativeRatingTarget = NativeRatingTarget.CommunityRating,
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Test Movie",
                ProductionYear = 2023,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);

            // Pre-populate cache with a known CsfdId so processor skips search
            var existingEntry = new CsfdCacheEntry
            {
                ItemId = itemId.ToString(),
                Status = CsfdCacheEntryStatus.ResolvedNoRating,
                CsfdId = "12345",
                CreatedUtc = DateTimeOffset.UtcNow,
                AttemptedUtc = DateTimeOffset.UtcNow,
                RetryAfterUtc = DateTimeOffset.UtcNow.AddHours(-1) // expired cooldown
            };
            await cacheStore.UpsertAsync(existingEntry, CancellationToken.None);

            var client = CreateClientReturningPercent(75);
            var rateLimiter = new CsfdRateLimiter(TimeSpan.Zero, TimeSpan.FromSeconds(1), NullLogger<CsfdRateLimiter>.Instance);

            var processor = new CsfdFetchProcessor(
                libraryManager.Object,
                cacheStore,
                client,
                rateLimiter,
                new DebugLogger(),
                NullLogger<CsfdFetchProcessor>.Instance);

            var request = new CsfdFetchRequest { ItemId = itemId.ToString(), Force = true };
            await processor.ProcessAsync(request, CancellationToken.None);

            var entry = await cacheStore.GetAsync(itemId.ToString(), CancellationToken.None);

            Assert.NotNull(entry);
            Assert.Equal(CsfdCacheEntryStatus.Resolved, entry!.Status);
            Assert.Equal(75, entry.Percent);
            Assert.Equal("12345", entry.CsfdId);

            // Verify metadata was persisted to library item
            Assert.True(movie.UpdateCalled);
            Assert.Equal("12345", movie.ProviderIds["Csfd"]);
            Assert.NotNull(movie.CommunityRating);
            Assert.True(Math.Abs(movie.CommunityRating!.Value - 7.5f) < 0.001f);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FetchProcessor_NoRating_PersistsProviderIdWithoutRating()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                Enabled = true,
                NativeRatingTarget = NativeRatingTarget.CommunityRating,
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "New Movie",
                ProductionYear = 2027,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);

            // Pre-populate cache with known CsfdId
            var existingEntry = new CsfdCacheEntry
            {
                ItemId = itemId.ToString(),
                Status = CsfdCacheEntryStatus.ResolvedNoRating,
                CsfdId = "99999",
                CreatedUtc = DateTimeOffset.UtcNow,
                AttemptedUtc = DateTimeOffset.UtcNow,
                RetryAfterUtc = DateTimeOffset.UtcNow.AddHours(-1)
            };
            await cacheStore.UpsertAsync(existingEntry, CancellationToken.None);

            var client = CreateClientReturningNoRating();
            var rateLimiter = new CsfdRateLimiter(TimeSpan.Zero, TimeSpan.FromSeconds(1), NullLogger<CsfdRateLimiter>.Instance);

            var processor = new CsfdFetchProcessor(
                libraryManager.Object,
                cacheStore,
                client,
                rateLimiter,
                new DebugLogger(),
                NullLogger<CsfdFetchProcessor>.Instance);

            var request = new CsfdFetchRequest { ItemId = itemId.ToString(), Force = true };
            await processor.ProcessAsync(request, CancellationToken.None);

            var entry = await cacheStore.GetAsync(itemId.ToString(), CancellationToken.None);

            Assert.NotNull(entry);
            Assert.Equal(CsfdCacheEntryStatus.ResolvedNoRating, entry!.Status);
            Assert.Equal("99999", entry.CsfdId);
            Assert.Null(entry.Percent);

            // Verify CSFD ID persisted to library item even without rating
            Assert.True(movie.UpdateCalled);
            Assert.Equal("99999", movie.ProviderIds["Csfd"]);
            Assert.Null(movie.CommunityRating);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FetchProcessor_OrphanErrorPermanent_DeletesStaleCacheEntry()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                Enabled = true,
            });

            var orphanItemId = Guid.NewGuid();
            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(orphanItemId)).Returns((Movie?)null);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);

            var existingEntry = new CsfdCacheEntry
            {
                ItemId = orphanItemId.ToString(),
                Status = CsfdCacheEntryStatus.ErrorPermanent,
                AttemptCount = 1,
                CreatedUtc = DateTimeOffset.UtcNow.AddMonths(-4),
                AttemptedUtc = DateTimeOffset.UtcNow.AddMonths(-4),
                LastError = "legacy ghost entry"
            };
            await cacheStore.UpsertAsync(existingEntry, CancellationToken.None);

            var client = CreateClientReturningPercent(75);
            var rateLimiter = new CsfdRateLimiter(TimeSpan.Zero, TimeSpan.FromSeconds(1), NullLogger<CsfdRateLimiter>.Instance);

            var processor = new CsfdFetchProcessor(
                libraryManager.Object,
                cacheStore,
                client,
                rateLimiter,
                new DebugLogger(),
                NullLogger<CsfdFetchProcessor>.Instance);

            var result = await processor.ProcessAsync(
                new CsfdFetchRequest { ItemId = orphanItemId.ToString(), Force = true },
                CancellationToken.None);

            var entry = await cacheStore.GetAsync(orphanItemId.ToString(), CancellationToken.None);

            Assert.Equal(FetchWorkResultKind.Success, result.Kind);
            Assert.Null(entry);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FetchProcessor_LowConfidenceCandidate_MarksNotFound()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                Enabled = true,
                MatchConfidenceThreshold = 1.0
            });

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Rare Film",
                ProductionYear = 2024,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);

            var handler = new RoutingResponseHandler(request =>
            {
                if (request.RequestUri!.AbsoluteUri.Contains("/hledat/?q=", StringComparison.Ordinal))
                {
                    return """
                        <html>
                          <body>
                            <h3 class="film-title-nooverflow">
                              <a href="/film/111111-completely-different/" >Completely Different</a>
                              <span>2024</span>
                            </h3>
                            <p class="search-name">(Nothing Similar)</p>
                          </body>
                        </html>
                        """;
                }

                return """
                    <html>
                      <body>
                        <div class="film-rating-average">81%</div>
                      </body>
                    </html>
                    """;
            });

            var client = new CsfdClient(
                new HttpClient(handler),
                new DebugLogger(),
                NullLogger<CsfdClient>.Instance,
                new AnubisChallengeSolver(NullLogger<AnubisChallengeSolver>.Instance));
            var rateLimiter = new CsfdRateLimiter(TimeSpan.Zero, TimeSpan.FromSeconds(1), NullLogger<CsfdRateLimiter>.Instance);

            var processor = new CsfdFetchProcessor(
                libraryManager.Object,
                cacheStore,
                client,
                rateLimiter,
                new DebugLogger(),
                NullLogger<CsfdFetchProcessor>.Instance);

            var result = await processor.ProcessAsync(
                new CsfdFetchRequest { ItemId = itemId.ToString(), Force = true },
                CancellationToken.None);

            var entry = await cacheStore.GetAsync(itemId.ToString(), CancellationToken.None);

            Assert.Equal(FetchWorkResultKind.Success, result.Kind);
            Assert.NotNull(entry);
            Assert.Equal(CsfdCacheEntryStatus.NotFound, entry!.Status);
            Assert.Null(entry.CsfdId);
            Assert.Equal("Rare Film 2024", entry.QueryUsed);
            Assert.False(movie.UpdateCalled);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetReviewItemsAsync_ResolvedNoRating_ReturnsMatchMetadata()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            CreatePlugin(tempRoot);

            var itemId = Guid.NewGuid();
            var movie = new TestMovie
            {
                Id = itemId,
                Name = "Awaiting Movie",
                OriginalTitle = "Original Awaiting Movie",
                ProductionYear = 2026,
                ProviderIds = new Dictionary<string, string>()
            };

            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(x => x.GetItemById(itemId)).Returns(movie);
            libraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { movie });

            var appPaths = CreateAppPathsMock(tempRoot);
            var cacheStore = new FileCsfdCacheStore(appPaths.Object, NullLogger<FileCsfdCacheStore>.Instance);
            await cacheStore.UpsertAsync(new CsfdCacheEntry
            {
                ItemId = itemId.ToString(),
                Status = CsfdCacheEntryStatus.ResolvedNoRating,
                CsfdId = "5555",
                MatchedTitle = "Wrong Match Maybe",
                MatchedYear = 2024,
                QueryUsed = "Awaiting Movie 2026",
                CreatedUtc = DateTimeOffset.UtcNow,
                AttemptedUtc = DateTimeOffset.UtcNow
            }, CancellationToken.None);

            var queue = new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance);
            var sut = new CsfdRatingService(
                libraryManager.Object,
                cacheStore,
                queue,
                CreateClientReturningNoRating(),
                NullLogger<CsfdRatingService>.Instance);

            var items = await sut.GetReviewItemsAsync(new[] { CsfdCacheEntryStatus.ResolvedNoRating }, includeUncached: false, CancellationToken.None);

            var reviewItem = Assert.Single(items);
            Assert.Equal(itemId.ToString(), reviewItem.ItemId);
            Assert.Equal("Awaiting Movie", reviewItem.Title);
            Assert.Equal("Original Awaiting Movie", reviewItem.OriginalTitle);
            Assert.Equal("ResolvedNoRating", reviewItem.Status);
            Assert.Equal("5555", reviewItem.CsfdId);
            Assert.Equal("Wrong Match Maybe", reviewItem.MatchedTitle);
            Assert.Equal(2024, reviewItem.MatchedYear);
            Assert.Equal("Awaiting Movie 2026", reviewItem.QueryUsed);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Override_BySharedCsfdId_ChangesEveryItemWithThatIdOnly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var plugin = CreatePlugin(tempRoot);
            plugin.UpdateConfiguration(new PluginConfiguration
            {
                NativeRatingTarget = NativeRatingTarget.Both,
                ClientCacheVersion = 0
            });

            var copies = new[] { "Movie 4K", "Movie CZ" }
                .Select(name => new TestMovie { Id = Guid.NewGuid(), Name = name, ProviderIds = new Dictionary<string, string>() })
                .ToList();
            var other = new TestMovie { Id = Guid.NewGuid(), Name = "Other", ProviderIds = new Dictionary<string, string>() };

            var libraryManager = new Mock<ILibraryManager>();
            foreach (var movie in copies.Append(other))
            {
                libraryManager.Setup(x => x.GetItemById(movie.Id)).Returns(movie);
            }

            var cacheStore = new FileCsfdCacheStore(CreateAppPathsMock(tempRoot).Object, NullLogger<FileCsfdCacheStore>.Instance);
            foreach (var (movie, csfdId) in new[] { (copies[0], "111"), (copies[1], "111"), (other, "222") })
            {
                await cacheStore.UpsertAsync(
                    new CsfdCacheEntry { ItemId = movie.Id.ToString(), CsfdId = csfdId, Status = CsfdCacheEntryStatus.Resolved },
                    CancellationToken.None);
            }

            var sut = new CsfdRatingService(
                libraryManager.Object,
                cacheStore,
                new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance),
                CreateClientReturningPercent(63),
                NullLogger<CsfdRatingService>.Instance);

            var found = await sut.FindCacheEntryAsync("111", CancellationToken.None);
            Assert.Equal(copies.Select(m => m.Id.ToString()).Order(), found!.Matches.Select(m => m.ItemId).Order());
            Assert.Equal(new[] { "Movie 4K", "Movie CZ" }, found.Matches.Select(m => m.LibraryTitle).Order());

            var result = await sut.OverrideCacheEntriesAsync(found.Matches.Select(m => m.ItemId).ToList(), "9499", null, CancellationToken.None);

            Assert.Equal(2, result.Matches.Count);
            foreach (var movie in copies)
            {
                var entry = await cacheStore.GetAsync(movie.Id.ToString(), CancellationToken.None);
                Assert.Equal("9499", entry!.CsfdId);
                Assert.Equal(63, entry.Percent);
                Assert.Equal("9499", movie.ProviderIds["Csfd"]);
            }

            Assert.Equal("222", (await cacheStore.GetAsync(other.Id.ToString(), CancellationToken.None))!.CsfdId);
            Assert.False(other.UpdateCalled);
            Assert.True(plugin.Configuration.ClientCacheVersion > 0);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Override_ByItemId_LeavesOtherItemsWithTheSameCsfdId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "csfd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            CreatePlugin(tempRoot).UpdateConfiguration(new PluginConfiguration());
            var cacheStore = new FileCsfdCacheStore(CreateAppPathsMock(tempRoot).Object, NullLogger<FileCsfdCacheStore>.Instance);
            var wrong = Guid.NewGuid().ToString();
            var right = Guid.NewGuid().ToString();
            foreach (var id in new[] { wrong, right })
            {
                await cacheStore.UpsertAsync(
                    new CsfdCacheEntry { ItemId = id, CsfdId = "111", Status = CsfdCacheEntryStatus.Resolved },
                    CancellationToken.None);
            }

            var sut = new CsfdRatingService(
                Mock.Of<ILibraryManager>(),
                cacheStore,
                new CsfdFetchQueue(Mock.Of<ICsfdFetchProcessor>(), NullLogger<CsfdFetchQueue>.Instance),
                CreateClientReturningPercent(63),
                NullLogger<CsfdRatingService>.Instance);

            var found = await sut.FindCacheEntryAsync(wrong, CancellationToken.None);
            Assert.Equal(wrong, Assert.Single(found!.Matches).ItemId);

            await sut.OverrideCacheEntriesAsync(new[] { wrong }, "9499", null, CancellationToken.None);

            Assert.Equal("9499", (await cacheStore.GetAsync(wrong, CancellationToken.None))!.CsfdId);
            Assert.Equal("111", (await cacheStore.GetAsync(right, CancellationToken.None))!.CsfdId);
            await Assert.ThrowsAsync<ArgumentException>(() => sut.OverrideCacheEntriesAsync(new[] { "x" }, "9499", null, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static CsfdClient CreateClientReturningPercent(int percent)
    {
        var handler = new StaticResponseHandler($"""
            <html>
              <body>
                <div class="film-rating-average">{percent}%</div>
              </body>
            </html>
            """);

        return new CsfdClient(
            new HttpClient(handler),
            new DebugLogger(),
            NullLogger<CsfdClient>.Instance,
            new AnubisChallengeSolver(NullLogger<AnubisChallengeSolver>.Instance));
    }

    private static CsfdClient CreateClientReturningNoRating()
    {
        var handler = new StaticResponseHandler("""
            <html>
              <body>
                <h1 class="film-header-name">Movie page with no rating</h1>
              </body>
            </html>
            """);

        return new CsfdClient(
            new HttpClient(handler),
            new DebugLogger(),
            NullLogger<CsfdClient>.Instance,
            new AnubisChallengeSolver(NullLogger<AnubisChallengeSolver>.Instance));
    }

    private sealed class StaticResponseHandler : HttpMessageHandler
    {
        private readonly string _responseContent;

        public StaticResponseHandler(string responseContent)
        {
            _responseContent = responseContent;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseContent)
            });
        }
    }

    private sealed class RoutingResponseHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string> _router;

        public RoutingResponseHandler(Func<HttpRequestMessage, string> router)
        {
            _router = router;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_router(request))
            });
        }
    }

    private sealed class TestMovie : Movie
    {
        public bool UpdateCalled { get; private set; }

        public ItemUpdateType? LastUpdateType { get; private set; }

        public override Task UpdateToRepositoryAsync(ItemUpdateType itemUpdateType, CancellationToken cancellationToken)
        {
            UpdateCalled = true;
            LastUpdateType = itemUpdateType;
            return Task.CompletedTask;
        }
    }
}

[CollectionDefinition("PluginSerial", DisableParallelization = true)]
public sealed class PluginSerialCollection
{
}
