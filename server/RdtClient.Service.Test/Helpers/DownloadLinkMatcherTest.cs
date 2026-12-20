using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class DownloadLinkMatcherTest
{
    [Theory]
    [InlineData("video.mkv")]
    [InlineData("Pack.zip")]
    [InlineData(null)]
    public void Match_KnownIdentity_RejectsUnidentifiedReplacementEvenWhenItIsTheOnlyLink(String? fileName)
    {
        var download = new Download
        {
            FileName = "video.mkv",
            ProviderPath = "Disc/video.mkv",
            Path = "https://example.invalid/old"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = fileName,
                RestrictedLink = "https://example.invalid/replacement"
            }
        };

        Assert.Null(DownloadLinkMatcher.Match(infos, download));
    }

    [Fact]
    public void Match_KnownIdentity_CanReuseItsUnchangedLinkWhenNoSourcePathsAreReturned()
    {
        var download = new Download
        {
            FileName = "video.mkv",
            ProviderPath = "Disc/video.mkv",
            Path = "https://example.invalid/same"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "video.mkv",
                RestrictedLink = download.Path
            }
        };

        Assert.Equal(infos[0], DownloadLinkMatcher.Match(infos, download));
    }

    [Theory]
    [InlineData("Disc2/video.mkv")]
    [InlineData(@"\Disc2\video.mkv")]
    public void Match_PersistedProviderIdentity_SelectsOwnRefreshedLink(String providerPath)
    {
        var download = new Download
        {
            FileName = "video.mkv",
            ProviderPath = providerPath,
            Path = "https://example.invalid/old"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "video.mkv",
                ProviderPath = "Disc1/video.mkv",
                RestrictedLink = "https://example.invalid/new-first"
            },
            new()
            {
                FileName = "video.mkv",
                ProviderPath = "Disc2/video.mkv",
                RestrictedLink = "https://example.invalid/new-second"
            }
        };

        Assert.Equal(infos[1], DownloadLinkMatcher.Match(infos, download));
    }

    [Fact]
    public void Match_KnownIdentityDisappeared_DoesNotAdoptTheOnlyRemainingSibling()
    {
        var download = new Download
        {
            FileName = "video.mkv",
            ProviderPath = "Disc2/video.mkv",
            Path = "https://example.invalid/old"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "video.mkv",
                ProviderPath = "Disc1/video.mkv",
                RestrictedLink = "https://example.invalid/new"
            }
        };

        Assert.Null(DownloadLinkMatcher.Match(infos, download));
    }

    [Fact]
    public void Match_CaseDistinctNames_UseExactNameWhenOldRecordHasNoIdentity()
    {
        var download = new Download
        {
            FileName = "video.mkv",
            Path = "https://example.invalid/old"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "Video.mkv",
                RestrictedLink = "https://example.invalid/new-upper"
            },
            new()
            {
                FileName = "video.mkv",
                RestrictedLink = "https://example.invalid/new-lower"
            }
        };

        Assert.Equal(infos[1], DownloadLinkMatcher.Match(infos, download));
    }

    [Fact]
    public void Match_DuplicateProviderPaths_AreNotTreatedAsUniqueIdentity()
    {
        var download = new Download
        {
            FileName = "video.mkv",
            ProviderPath = "Disc/video.mkv",
            Path = "https://example.invalid/old"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "video.mkv",
                ProviderPath = "Disc/video.mkv",
                RestrictedLink = "https://example.invalid/new-first"
            },
            new()
            {
                FileName = "video.mkv",
                ProviderPath = "Disc/video.mkv",
                RestrictedLink = "https://example.invalid/new-second"
            }
        };

        Assert.Null(DownloadLinkMatcher.Match(infos, download));
    }

    [Fact]
    public void Match_ByFileName_ReturnsMatchingInfo()
    {
        var download = new Download
        {
            FileName = "episode.mkv",
            Path = "https://cdn.example.com/old-token/episode.mkv"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "other.mkv",
                RestrictedLink = "https://cdn.example.com/new/other.mkv"
            },
            new()
            {
                FileName = "episode.mkv",
                RestrictedLink = "https://cdn.example.com/new/episode.mkv"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.NotNull(result);
        Assert.Equal("https://cdn.example.com/new/episode.mkv", result.RestrictedLink);
    }

    [Fact]
    public void Match_ByUrlSegment_WhenFileNameMissing_ReturnsMatchingInfo()
    {
        var download = new Download
        {
            Path = "https://cdn.example.com/old-token/Yakuza.Fianc%C3%A9.S01E05.mkv"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "Yakuza.Fiancé.S01E05.mkv",
                RestrictedLink = "https://cdn.example.com/new-token/Yakuza.Fianc%C3%A9.S01E05.mkv"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.NotNull(result);
        Assert.Equal("https://cdn.example.com/new-token/Yakuza.Fianc%C3%A9.S01E05.mkv", result.RestrictedLink);
    }

    [Fact]
    public void Match_SingleFileTorrent_ReturnsOnlyInfo()
    {
        var download = new Download
        {
            Path = "https://cdn.example.com/old-token/movie.mkv"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "movie.mkv",
                RestrictedLink = "https://cdn.example.com/new-token/movie.mkv"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.NotNull(result);
        Assert.Equal("https://cdn.example.com/new-token/movie.mkv", result.RestrictedLink);
    }

    [Fact]
    public void Match_MultipleFilesWithoutMatch_ReturnsNull()
    {
        var download = new Download
        {
            Path = "https://cdn.example.com/old-token/unknown.mkv"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "a.mkv",
                RestrictedLink = "https://cdn.example.com/new/a.mkv"
            },
            new()
            {
                FileName = "b.mkv",
                RestrictedLink = "https://cdn.example.com/new/b.mkv"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.Null(result);
    }

    [Fact]
    public void Match_DuplicateFileNames_LinkUnchanged_ReturnsOwnLink()
    {
        var download = new Download
        {
            FileName = "eboot.bin",
            Path = "https://alldebrid.com/f/second"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "eboot.bin",
                RestrictedLink = "https://alldebrid.com/f/first"
            },
            new()
            {
                FileName = "eboot.bin",
                RestrictedLink = "https://alldebrid.com/f/second"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.NotNull(result);
        Assert.Equal("https://alldebrid.com/f/second", result.RestrictedLink);
    }

    [Fact]
    public void Match_DuplicateFileNames_LinksRefreshed_ReturnsNull()
    {
        var download = new Download
        {
            FileName = "eboot.bin",
            Path = "https://alldebrid.com/f/old-second"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = "eboot.bin",
                RestrictedLink = "https://alldebrid.com/f/new-first"
            },
            new()
            {
                FileName = "eboot.bin",
                RestrictedLink = "https://alldebrid.com/f/new-second"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.Null(result);
    }

    [Fact]
    public void Match_DuplicateUrlSegments_WhenFileNameMissing_ReturnsNull()
    {
        var download = new Download
        {
            Path = "https://cdn.example.com/old-token/sub/eboot.bin"
        };

        var infos = new List<DownloadInfo>
        {
            new()
            {
                FileName = null,
                RestrictedLink = "https://cdn.example.com/new-token/eboot.bin"
            },
            new()
            {
                FileName = null,
                RestrictedLink = "https://cdn.example.com/new-token/sub/eboot.bin"
            }
        };

        var result = DownloadLinkMatcher.Match(infos, download);

        Assert.Null(result);
    }
}
