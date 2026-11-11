using System.Text;
using Microsoft.Data.Sqlite;
using Recall.Core.Extraction;
using Recall.Core.Scanning;
using Recall.Core.Storage;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Recall.Core.Tests;

public sealed class TextIndexingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"recall-index-tests-{Guid.NewGuid():N}");
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private FileMetadataStore CreateStore() => new(Path.Combine(_directory, "data", "recall.db"));

    private SqliteConnection Connect(FileMetadataStore store)
    {
        var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    private async Task<ScannedFile> WriteFile(string name, byte[] bytes)
    {
        var folder = Path.Combine(_directory, "documents");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        await File.WriteAllBytesAsync(path, bytes, Token);
        var info = new FileInfo(path);
        return new(path, name, info.Extension, info.Length, info.LastWriteTimeUtc);
    }

    private string? ReadField(FileMetadataStore store, string path, string column)
    {
        using var connection = Connect(store);
        using var command = connection.CreateCommand();
        // column is fixed by each test; document paths always use parameters.
        command.CommandText = $"SELECT {column} FROM file_text AS t JOIN file_metadata AS m ON m.id = t.file_id WHERE full_path = $path;";
        command.Parameters.AddWithValue("$path", path);
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task MigratesM5DatabaseAndPreservesMetadataIds()
    {
        var store = CreateStore();
        Directory.CreateDirectory(Path.GetDirectoryName(store.DatabasePath)!);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE file_metadata (
                    id INTEGER PRIMARY KEY, full_path TEXT NOT NULL COLLATE BINARY UNIQUE,
                    filename TEXT NOT NULL, extension TEXT NOT NULL, size INTEGER NOT NULL CHECK(size >= 0),
                    modified_at_utc TEXT NOT NULL, scanned_at_utc TEXT NOT NULL);
                INSERT INTO file_metadata VALUES
                    (42, '/selected/original.txt', 'original.txt', '.txt', 3,
                    '2026-01-02T03:04:05.0000000Z', '2026-01-02T03:04:05.0000000Z');
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        await store.InitializeAsync(Token);
        await store.InitializeAsync(Token);
        Assert.Equal(42, (await store.GetFileAsync("/selected/original.txt", Token))!.Id);
        Assert.Equal(1, await store.GetFileCountAsync(Token));
        Assert.Equal(0, await store.GetTextFileCountAsync(Token));
    }

    [Fact]
    public async Task MigratesExistingTextIndexAndCountsExtractedFilesThroughPartialIndex()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var text = await WriteFile("indexed.txt", Encoding.UTF8.GetBytes("remembered content"));
        var other = await WriteFile("archive.zip", Encoding.UTF8.GetBytes("unsupported"));
        await store.IndexScanAsync([text, other], new PlainTextExtractor(1024), cancellationToken: Token);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DROP INDEX file_text_extracted_count; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        await store.InitializeAsync(Token);
        await store.InitializeAsync(Token);
        Assert.Equal(1, await store.GetTextFileCountAsync(Token));
        using var migrated = Connect(store);
        using var verification = migrated.CreateCommand();
        verification.CommandText = "PRAGMA user_version;";
        Assert.Equal(4L, verification.ExecuteScalar());
        verification.CommandText = "EXPLAIN QUERY PLAN SELECT COUNT(*) FROM file_text WHERE status = 'Extracted';";
        using var planReader = verification.ExecuteReader();
        Assert.True(planReader.Read());
        var plan = planReader.GetString(3);
        Assert.Contains("file_text_extracted_count", plan);
    }

    [Fact]
    public async Task SavesNormalizedTextAndSkipReasonsAcrossRestart()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var text = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("ingat 123\r\nclear-sky index"));
        var pdf = await WriteFile("paper.pdf", [1, 2]);
        var broken = await WriteFile("broken.txt", [0xc3, 0x28]);
        var result = await store.IndexScanAsync([text, pdf, broken], new PlainTextExtractor(1024), cancellationToken: Token);
        Assert.Equal(3, result.StoredFiles);
        Assert.Equal(1, result.ExtractedFiles);
        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.Unsupported]);
        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.InvalidEncoding]);
        Assert.Equal(1, await CreateStore().GetTextFileCountAsync(Token));
        Assert.Equal("ingat 123\nclear-sky index", ReadField(store, text.FullPath, "content"));
        Assert.Null(ReadField(store, broken.FullPath, "content"));
        Assert.Equal("InvalidEncoding", ReadField(store, broken.FullPath, "status"));
    }

    [Fact]
    public async Task SkippedFileDetailsKeepPathsAndReasonsWhileUnsupportedFilesAreSummarized()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var unsupported = await WriteFile("archive.zip", Encoding.UTF8.GetBytes("not extracted"));
        var large = await WriteFile("large.txt", new byte[1025]);
        var binary = await WriteFile("binary.txt", [0]);
        var invalid = await WriteFile("invalid.txt", [0xc3, 0x28]);
        var good = await WriteFile("good.txt", Encoding.UTF8.GetBytes("searchable content"));

        var result = await store.IndexScanAsync([unsupported, large, binary, invalid, good],
            new PlainTextExtractor(1024), cancellationToken: Token);

        var details = Assert.IsAssignableFrom<IReadOnlyList<SkippedFileDetail>>(result.SkippedFileDetails);
        Assert.Equal(new[]
        {
            new SkippedFileDetail(large.FullPath, TextExtractionStatus.TooLarge),
            new SkippedFileDetail(binary.FullPath, TextExtractionStatus.Binary),
            new SkippedFileDetail(invalid.FullPath, TextExtractionStatus.InvalidEncoding)
        }, details);
        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.Unsupported]);
        Assert.Equal(5, result.StoredFiles);
        Assert.Equal(1, result.StoredTextFiles);
        Assert.Equal(unsupported.FullPath, Assert.Single(await store.SearchAsync("archive", cancellationToken: Token)).FullPath);
        Assert.Single(await store.SearchAsync("searchable content", cancellationToken: Token));
    }

    [Fact]
    public async Task DiagnosticSamplesAreBoundedWithoutDroppingCountsOrFilenameIndexEntries()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var files = new List<ScannedFile>();
        for (var index = 0; index < TextIndexResult.MaximumSkippedFileDetails + 5; index++)
            files.Add(await WriteFile($"large-{index:000}.txt", Encoding.UTF8.GetBytes("oversized")));

        var result = await store.IndexScanAsync(files, new PlainTextExtractor(1), cancellationToken: Token);

        var details = Assert.IsAssignableFrom<IReadOnlyList<SkippedFileDetail>>(result.SkippedFileDetails);
        Assert.Equal(TextIndexResult.MaximumSkippedFileDetails, details.Count);
        Assert.Equal(files.Take(TextIndexResult.MaximumSkippedFileDetails).Select(file => file.FullPath),
            details.Select(detail => detail.FullPath));
        Assert.All(details, detail => Assert.Equal(TextExtractionStatus.TooLarge, detail.Status));
        Assert.Equal(files.Count, result.SkippedFiles[TextExtractionStatus.TooLarge]);
        Assert.Equal(files.Count, result.StoredFiles);
        Assert.Equal(files.Count, (await store.SearchAsync("large", 500, Token)).Count);
    }

    [Fact]
    public async Task NewIndexBatchesDoNotRetainDiagnosticSamplesFromPreviousBatches()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var bad = await WriteFile("large.txt", Encoding.UTF8.GetBytes("oversized"));
        var first = await store.IndexScanAsync([bad], new PlainTextExtractor(1), cancellationToken: Token);
        Assert.Single(first.SkippedFileDetails!);
        var good = await WriteFile("good.txt", Encoding.UTF8.GetBytes("ready"));

        var second = await store.IndexScanAsync([good], new PlainTextExtractor(1024), cancellationToken: Token);

        Assert.Empty(second.SkippedFileDetails!);
        Assert.Empty(second.SkippedFiles);
        Assert.Equal(2, second.StoredFiles);
        Assert.Equal(1, second.StoredTextFiles);
    }

    [Fact]
    public async Task UnchangedTextIsReusedAndChangedTextIsReplaced()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("before"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE file_text SET processed_at_utc = '2000-01-01T00:00:00.0000000Z';";
            command.ExecuteNonQuery();
        }
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        Assert.Equal("2000-01-01T00:00:00.0000000Z", ReadField(store, file.FullPath, "processed_at_utc"));
        Assert.Single(await store.SearchAsync("before", cancellationToken: Token));
        var updated = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("after - different"));
        await store.IndexScanAsync([updated], extractor, cancellationToken: Token);
        Assert.Equal("after - different", ReadField(store, file.FullPath, "content"));
        Assert.Equal(1, await store.GetFileCountAsync(Token));
        Assert.Empty(await store.SearchAsync("before", cancellationToken: Token));
        Assert.Single(await store.SearchAsync("after different", cancellationToken: Token));
    }

    [Theory]
    [InlineData("notes.txt", true)]
    [InlineData("archive.zip", false)]
    [InlineData("image.png", false)]
    public async Task UnchangedScanDoesNotWriteToTheSearchIndex(string filename, bool hasText)
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile(filename, Encoding.UTF8.GetBytes("remembered content"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            const string probe = "INSERT INTO file_search(rowid, filename, content) VALUES (999, 'probe', 'probe');";
            command.CommandText = probe;
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM file_search WHERE rowid = 999;";
            command.ExecuteNonQuery();
            // Instrument only this test database. FTS5 stores ordinary table content here;
            // rejecting inserts proves an unchanged scan avoids rewriting the FTS row.
            command.CommandText = """
                CREATE TRIGGER reject_search_rewrite BEFORE INSERT ON file_search_content
                BEGIN SELECT RAISE(ABORT, 'unexpected FTS write'); END;
                """;
            command.ExecuteNonQuery();
            // Positive control: ensure the guard actually intercepts virtual-table writes.
            command.CommandText = probe;
            var error = Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
            Assert.Equal(19, error.SqliteErrorCode);
        }

        var root = Path.GetDirectoryName(file.FullPath)!;
        var scan = await new FileScanner().ScanAsync([root], cancellationToken: Token);
        var result = await store.SynchronizeScanAsync(scan, [root], extractor, cancellationToken: Token);

        Assert.Equal(1, result.StoredFiles);
        Assert.Equal(hasText ? 1 : 0, result.StoredTextFiles);
        Assert.Equal(0, result.RemovedFiles);
        Assert.Equal(file.FullPath, Assert.Single(await store.SearchAsync(Path.GetFileNameWithoutExtension(filename),
            cancellationToken: Token)).FullPath);
        Assert.Equal(hasText ? 1 : 0, (await store.SearchAsync("remembered content", cancellationToken: Token)).Count);
        Assert.Equal(hasText ? 0 : 1, result.SkippedFiles.GetValueOrDefault(TextExtractionStatus.Unsupported));
        Assert.Equal("remembered content", await File.ReadAllTextAsync(file.FullPath, Token));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("filename")]
    [InlineData("content")]
    public async Task UnsupportedFilesRepairMissingOrMismatchedSearchEntries(string damage)
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("archive.zip", Encoding.UTF8.GetBytes("not supported"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            command.CommandText = damage switch
            {
                "missing" => "DELETE FROM file_search;",
                "filename" => "UPDATE file_search SET filename = 'obsoletefilename.zip';",
                _ => "UPDATE file_search SET content = 'stalecontent';"
            };
            command.ExecuteNonQuery();
        }

        var result = await store.IndexScanAsync([file], extractor, cancellationToken: Token);

        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.Unsupported]);
        var match = Assert.Single(await store.SearchAsync("archive", cancellationToken: Token));
        Assert.Equal(file.FullPath, match.FullPath);
        Assert.Equal(TextExtractionStatus.Unsupported, match.ExtractionStatus);
        Assert.Empty(match.Snippet);
        Assert.Empty(await store.SearchAsync("obsoletefilename", cancellationToken: Token));
        Assert.Empty(await store.SearchAsync("stalecontent", cancellationToken: Token));
    }

    [Fact]
    public async Task PreviouslyUnsupportedFileIsExtractedWhenAParserBecomesAvailable()
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        page.AddText("newly searchable contents", 12, new PdfPoint(40, 750), font);
        var file = await WriteFile("report.pdf", builder.Build());
        var store = CreateStore();
        await store.InitializeAsync(Token);
        await store.IndexScanAsync([file], new PlainTextExtractor(1024), cancellationToken: Token);
        Assert.Equal(TextExtractionStatus.Unsupported,
            Assert.Single(await store.SearchAsync("report", cancellationToken: Token)).ExtractionStatus);
        Assert.Empty(await store.SearchAsync("newly searchable", cancellationToken: Token));

        var result = await store.IndexScanAsync([file], new FileTextExtractor(1024, 1024 * 1024, 4096),
            cancellationToken: Token);

        Assert.Equal(1, result.ExtractedFiles);
        Assert.Equal(0, result.SkippedFiles.GetValueOrDefault(TextExtractionStatus.Unsupported));
        var match = Assert.Single(await store.SearchAsync("newly searchable", cancellationToken: Token));
        Assert.Equal(file.FullPath, match.FullPath);
        Assert.Equal(TextExtractionStatus.Extracted, match.ExtractionStatus);
        Assert.Equal("newly searchable contents", match.Snippet);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedTextRepairsMissingOrMismatchedSearchEntries(bool wrongFilename)
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("remembered content"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        using (var connection = Connect(store))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE file_text SET processed_at_utc = '2000-01-01T00:00:00.0000000Z';";
            command.ExecuteNonQuery();
            command.CommandText = wrongFilename
                ? "UPDATE file_search SET filename = 'obsoletefilename.txt';"
                : "DELETE FROM file_search;";
            command.ExecuteNonQuery();
        }
        Assert.Empty(await store.SearchAsync("notes", cancellationToken: Token));

        await store.IndexScanAsync([file], extractor, cancellationToken: Token);

        Assert.Equal(file.FullPath, Assert.Single(await store.SearchAsync("notes", cancellationToken: Token)).FullPath);
        Assert.Single(await store.SearchAsync("remembered content", cancellationToken: Token));
        Assert.Empty(await store.SearchAsync("obsoletefilename", cancellationToken: Token));
        Assert.Equal("2000-01-01T00:00:00.0000000Z", ReadField(store, file.FullPath, "processed_at_utc"));
    }

    [Fact]
    public async Task FailedReextractionClearsStaleTextAndContinuesWithOtherFiles()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("old text"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        var broken = await WriteFile("notes.txt", [0xc3, 0x28]);
        var good = await WriteFile("good.md", Encoding.UTF8.GetBytes("new text"));
        var result = await store.IndexScanAsync([broken, good], extractor, cancellationToken: Token);
        Assert.Null(ReadField(store, file.FullPath, "content"));
        Assert.Equal("InvalidEncoding", ReadField(store, file.FullPath, "status"));
        Assert.Equal("new text", ReadField(store, good.FullPath, "content"));
        Assert.Equal(1, result.ExtractedFiles);
    }

    [Fact]
    public async Task SmallerLimitDoesNotReusePreviouslyExtractedOversizedText()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("12345"));
        await store.IndexScanAsync([file], new PlainTextExtractor(10), cancellationToken: Token);
        var result = await store.IndexScanAsync([file], new PlainTextExtractor(4), cancellationToken: Token);
        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.TooLarge]);
        Assert.Null(ReadField(store, file.FullPath, "content"));
    }

    [Fact]
    public async Task UnavailableFileIsNotReusedAndCanBeRetriedAfterRecovery()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("12345"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        File.Delete(file.FullPath);
        var result = await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        Assert.Equal(1, result.SkippedFiles[TextExtractionStatus.Unavailable]);
        Assert.Null(ReadField(store, file.FullPath, "content"));
        var recovered = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("recovered"));
        await store.IndexScanAsync([recovered], extractor, cancellationToken: Token);
        Assert.Equal("recovered", ReadField(store, recovered.FullPath, "content"));
    }

    [Fact]
    public async Task CancellationRollsBackMetadataAndTextTogether()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("old text"));
        var extractor = new PlainTextExtractor(1024);
        await store.IndexScanAsync([file], extractor, cancellationToken: Token);
        var before = await store.GetFileAsync(file.FullPath, Token);
        var updated = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("new text - longer"));
        using var cancellation = new CancellationTokenSource();
        IEnumerable<ScannedFile> CancelAfterFirst()
        {
            yield return updated;
            cancellation.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.IndexScanAsync(
            CancelAfterFirst(), extractor, cancellationToken: cancellation.Token));
        Assert.Equal(before, await store.GetFileAsync(file.FullPath, Token));
        Assert.Equal("old text", ReadField(store, file.FullPath, "content"));
    }

    [Fact]
    public async Task DatabaseFailureRollsBackTheEntireTextBatch()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("new text"));
        await Assert.ThrowsAsync<SqliteException>(() => store.IndexScanAsync(
            [file, file with { FullPath = Path.Combine(_directory, "invalid.txt"), Size = -1 }],
            new PlainTextExtractor(1024), cancellationToken: Token));
        Assert.Equal(0, await store.GetFileCountAsync(Token));
        Assert.Equal(0, await store.GetTextFileCountAsync(Token));
    }

    [Fact]
    public async Task MetadataOnlyUpdateInvalidatesTextWhenFileChanges()
    {
        var store = CreateStore();
        await store.InitializeAsync(Token);
        var file = await WriteFile("notes.txt", Encoding.UTF8.GetBytes("old text"));
        await store.IndexScanAsync([file], new PlainTextExtractor(1024), cancellationToken: Token);
        await store.SaveScanAsync([file with { Size = 999 }], Token);
        Assert.Equal(0, await store.GetTextFileCountAsync(Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
