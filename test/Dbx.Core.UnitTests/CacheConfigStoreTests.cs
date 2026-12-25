using System;
using System.Collections.Generic;
using System.IO;
using IntelliTect.Dropbox;
using Xunit;

namespace Dbx.Core.UnitTests;

public sealed class CacheConfigStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dbx-config-").FullName;
    private readonly CacheConfigStore _store;

    public CacheConfigStoreTests() => _store = new CacheConfigStore(Path.Combine(_folder, "new"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Save_ThenLoad_ReturnsTheSameOverrides_WhateverTheCaseOfTheEmail()
    {
        _store.SaveOverrides(new Dictionary<string, string> { ["Me@Example.com"] = "first.db" });
        _store.SaveOverrides(new Dictionary<string, string> { ["Me@Example.com"] = "second.db" });

        var loaded = new CacheConfigStore(Path.GetDirectoryName(_store.ConfigFilePath)!).LoadOverrides();

        Assert.Equal("second.db", Assert.Single(loaded).Value);
        Assert.Equal("second.db", loaded["me@example.com"]);
        Assert.Equal(new[] { _store.ConfigFilePath }, Directory.GetFiles(Path.GetDirectoryName(_store.ConfigFilePath)!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("{}")]
    public void Load_WithoutAUsableFile_ReturnsNoOverrides(string? content)
    {
        if (content != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigFilePath)!);
            File.WriteAllText(_store.ConfigFilePath, content);
        }

        Assert.Empty(_store.LoadOverrides());
    }
}
