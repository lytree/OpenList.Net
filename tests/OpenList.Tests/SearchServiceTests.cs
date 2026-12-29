using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using TUnit.Core;
using OpenList.Vfs;

namespace OpenList.Tests;

/// <summary>
/// Phase 13 — 搜索索引增量更新：ObjsUpdateHooks 发布/订阅、SearchService 增量索引、
/// 设置门控（search_index/auto_update_index）、启动恢复（InitIndexAsync）。
/// 串行化执行：parent-lock 依赖跨测试共享的静态字典，需避免同类内并行干扰。
/// </summary>
[NotInParallel("SearchService")]
public class SearchServiceTests
{
    // ---------------- ObjsUpdateHooks ----------------

    [Test]
    public async Task ObjsUpdateHooks_Invokes_Directory_Handler_On_Publish()
    {
        var hooks = new ObjsUpdateHooks();
        var received = new List<(string Parent, int Count)>();
        hooks.Subscribe((parent, entries, _) =>
        {
            received.Add((parent, entries.Count));
            return Task.CompletedTask;
        });

        await hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" }, new() { Name = "b.txt" } });

        await Assert.That(received).Count().IsEqualTo(1);
        await Assert.That(received[0].Parent).IsEqualTo("/docs");
        await Assert.That(received[0].Count).IsEqualTo(2);
    }

    [Test]
    public async Task ObjsUpdateHooks_Invokes_PathRemoved_Handler()
    {
        var hooks = new ObjsUpdateHooks();
        var removed = new List<string>();
        hooks.Subscribe((_, _, _) => Task.CompletedTask, (path, _) =>
        {
            removed.Add(path);
            return Task.CompletedTask;
        });

        await hooks.PublishPathRemovedAsync("/docs/old.txt");

        await Assert.That(removed).Count().IsEqualTo(1);
        await Assert.That(removed[0]).IsEqualTo("/docs/old.txt");
    }

    [Test]
    public async Task ObjsUpdateHooks_Isolates_Handler_Exceptions()
    {
        var hooks = new ObjsUpdateHooks();
        hooks.Subscribe((_, _, _) => throw new InvalidOperationException("boom"));

        // 单个订阅者抛异常不应冒泡到发布者（否则会破坏文件系统请求）。
        await hooks.PublishDirectoryUpdateAsync("/", new List<Obj>());
    }

    // ---------------- SearchService 增量索引 ----------------

    [Test]
    public async Task PublishDirectoryUpdateAsync_Adds_New_Entries()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();

        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj>
        {
            new() { Name = "a.txt", Size = 10 },
            new() { Name = "sub", IsDir = true },
        });

        var rows = await fixture.Db().SearchIndex.ToListAsync();
        await Assert.That(rows).Count().IsEqualTo(2);
        await Assert.That(rows.Any(r => r.Parent == "/docs" && r.Name == "a.txt" && r.Size == 10)).IsTrue();
        await Assert.That(rows.Any(r => r.Parent == "/docs" && r.Name == "sub" && r.IsDir)).IsTrue();
        await Assert.That(rows.Any(r => r.Path == "/docs/a.txt")).IsTrue();
    }

    [Test]
    public async Task PublishDirectoryUpdateAsync_Removes_Stale_Entries()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj>
        {
            new() { Name = "a.txt" },
            new() { Name = "b.txt" },
        });
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj>
        {
            new() { Name = "a.txt" },
        });

        var rows = await fixture.Db().SearchIndex.ToListAsync();
        await Assert.That(rows).Count().IsEqualTo(1);
        await Assert.That(rows[0].Name).IsEqualTo("a.txt");
    }

    [Test]
    public async Task PublishPathRemovedAsync_Deletes_Path_And_Subtree()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        // /docs/{keep,drop.txt,drop/…}；再单独建立 /docs2 验证不会被误删。
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj>
        {
            new() { Name = "keep.txt" },
            new() { Name = "drop.txt" },
            new() { Name = "drop", IsDir = true },
        });
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs/drop", new List<Obj>
        {
            new() { Name = "nested.txt" },
        });
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs2", new List<Obj>
        {
            new() { Name = "other.txt" },
        });

        await fixture.Hooks.PublishPathRemovedAsync("/docs/drop.txt");
        await fixture.Hooks.PublishPathRemovedAsync("/docs/drop");

        var names = (await fixture.Db().SearchIndex.ToListAsync()).Select(r => r.Path).OrderBy(p => p).ToList();
        await Assert.That(names).Contains("/docs/keep.txt");
        await Assert.That(names).Contains("/docs2/other.txt");
        await Assert.That(names.Any(p => p.StartsWith("/docs/drop"))).IsFalse();
    }

    [Test]
    public async Task PublishDirectoryUpdateAsync_Skips_When_Index_Not_Built_Yet()
    {
        // 不调用 InitIndexAsync / BuildIndexAsync → _lastDoneTime 为空 → 禁止增量。
        // 只设置 search_index / auto_update_index 两个开关，但不写“已完成”进度。
        await using var fixture = new Fixture();
        await fixture.SaveSetting("search_index", "database");
        await fixture.SaveSetting("auto_update_index", "true");

        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });

        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task PublishDirectoryUpdateAsync_Skips_When_AutoUpdateIndex_Disabled()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        // 关闭 auto_update_index（保留 search_index=database）。
        await fixture.SaveSetting("auto_update_index", "false");
        fixture.InitIndex(); // 让“已构建”标记生效，隔离本测试只验证 auto_update_index 门控。

        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });

        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task PublishDirectoryUpdateAsync_Skips_For_Non_Database_Backend()
    {
        await using var fixture = new Fixture();
        // 后端保持默认 none。
        fixture.InitIndex();

        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });

        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task InitIndexAsync_Restores_LastDoneTime_From_Persisted_Progress()
    {
        await using var fixture = new Fixture();
        // 先持久化一条“已完成”的进度（含 last_done_time），模拟上次成功构建后重启。
        await fixture.SaveSetting("index_progress",
            """{"obj_count":5,"is_done":true,"last_done_time":"2026-08-28T00:00:00+00:00","error":""}""");

        var r = await fixture.Search.InitIndexAsync();
        await Assert.That(r.Code).IsEqualTo(200);

        // 恢复后增量更新应被允许。
        fixture.SetDatabaseBackend();
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });
        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task InitIndexAsync_Recovers_Stale_Running_State()
    {
        await using var fixture = new Fixture();
        // 崩溃遗留：is_done=false → 恢复后增量更新应重新被允许。
        await fixture.SaveSetting("index_progress",
            """{"obj_count":3,"is_done":false,"last_done_time":"2026-08-27T00:00:00+00:00","error":""}""");

        var r = await fixture.Search.InitIndexAsync();
        await Assert.That(r.Code).IsEqualTo(200);

        var progress = (await fixture.Search.GetProgressAsync()).Data!;
        await Assert.That(progress.State).IsEqualTo("idle");

        fixture.SetDatabaseBackend();
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });
        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task ClearIndexAsync_Persists_Empty_Progress()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });

        var r = await fixture.Search.ClearIndexAsync();
        await Assert.That(r.Code).IsEqualTo(200);
        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(0);

        var item = (await fixture.GetSetting("index_progress")).Data!;
        await Assert.That(item.Value).Contains("\"is_done\":true");
    }

    // ---------------- FileSystemService → 钩子集成 ----------------

    [Test]
    public async Task MkdirAsync_Publishes_Parent_Directory_Update()
    {
        var hooks = new ObjsUpdateHooks();
        var received = new List<string>();
        hooks.Subscribe((parent, entries, _) =>
        {
            lock (received) { received.Add($"{parent}:{entries.Count}"); }
            return Task.CompletedTask;
        });

        var mount = new MountService();
        var mem = new MemoryFileSystem();
        mount.Root.Mount("/test", mem);
        var fs = new FileSystemService(mount, null, null, hooks);

        var r = await fs.MkdirAsync("/test/newdir", new User { Id = 1, Username = "t" });
        await Assert.That(r.Code).IsEqualTo(200);

        // PublishDir 是 fire-and-forget，轮询等待订阅者收到父目录 /test 的更新。
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (received)
            {
                if (received.Count > 0) break;
            }
            await Task.Delay(20);
        }

        List<string> snapshot;
        lock (received) { snapshot = new List<string>(received); }
        await Assert.That(snapshot.Count).IsGreaterThan(0);
        await Assert.That(snapshot[0]).IsEqualTo("/test:1");
    }

    [Test]
    public async Task ListAsync_Publishes_Directory_Update()
    {
        var hooks = new ObjsUpdateHooks();
        var received = new List<string>();
        hooks.Subscribe((parent, entries, _) =>
        {
            lock (received) { received.Add($"{parent}:{entries.Count}"); }
            return Task.CompletedTask;
        });

        var mount = new MountService();
        var mem = new MemoryFileSystem();
        mount.Root.Mount("/test", mem);
        await using (var s = mount.Root.OpenFile("/test/a.txt", FileMode.Create, FileAccess.Write))
            await s.WriteAsync(Encoding.UTF8.GetBytes("x"));
        var fs = new FileSystemService(mount, null, null, hooks);

        var r = await fs.ListAsync(new FsListReq { Path = "/test" }, new User { Id = 1, Username = "t" });
        await Assert.That(r.Code).IsEqualTo(200);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (received)
            {
                if (received.Count > 0) break;
            }
            await Task.Delay(20);
        }

        List<string> snapshot;
        lock (received) { snapshot = new List<string>(received); }
        await Assert.That(snapshot.Count).IsGreaterThan(0);
        await Assert.That(snapshot[0]).IsEqualTo("/test:1");
    }

    [Test]
    public async Task Modified_Index_Stable_Pages_And_Incremental_Updates()
    {
        var pg = Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
        await using var fixture = new Fixture(pg);
        fixture.SetDatabaseBackend();
        var rows = Enumerable.Range(0, 10000).Select(i => new Obj {
            Name = $"第{i}集.mp4", Size = 42, Modified = DateTimeOffset.UnixEpoch.AddSeconds(i % 17)
        }).ToList();
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", rows);
        await fixture.AddMeta("/docs", hide: "^第0集", hideSub: true);
        rows[1].Modified = DateTimeOffset.UnixEpoch.AddDays(1);
        rows[1].Size = 51;
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", rows);
        var req = new SearchReq { Parent = "/docs", Sort = "modified", Order = "desc", PerPage = 500, Keywords = "集 MP4" };
        var paths = new List<string>();
        for (var page = 1; page <= 20; page++)
        {
            req.Page = page;
            var resp = await fixture.Search.SearchAsync(req, new User { Id = 0 });
            await Assert.That(resp.Data!.Total).IsEqualTo(9999);
            if (page == 1)
            {
                await Assert.That(resp.Data.Content.First().Size).IsEqualTo(51L);
                await Assert.That(resp.Data.Content.First().Name).IsEqualTo(rows[1].Name);
            }
            paths.AddRange(resp.Data.Content.Select(n => n.Name));
        }
        var expected = rows.Skip(1).OrderByDescending(r => r.Modified)
            .ThenBy(r => int.Parse(r.Name[1..r.Name.IndexOf('集')])).Select(r => r.Name);
        await Assert.That(paths.SequenceEqual(expected)).IsTrue();
    }

    // ---------------- 搜索访问控制过滤（镜像 Go SearchFiltered） ----------------

    [Test]
    public async Task SearchDatabaseAsync_Hides_Meta_Hidden_Files_From_Anonymous_Guest()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.AddIndexEntry("/docs", "visible.txt");
        await fixture.AddIndexEntry("/docs", "secret.txt");
        await fixture.AddMeta("/docs", hide: "secret\\.txt", hideSub: true);

        // 匿名访客（Id=0）看不到被隐藏的 secret.txt。
        var guest = new User { Id = 0, Username = "guest" };
        var r1 = await fixture.Search.SearchAsync(new SearchReq { Keywords = "txt", Recursive = true }, guest);
        await Assert.That(r1.Data!.Total).IsEqualTo(1);
        await Assert.That(r1.Data.Content[0].Name).IsEqualTo("visible.txt");

        // 已登录身份（Id>0）可查看隐藏文件，能看到全部。
        var admin = new User { Id = 2, Username = "p" };
        var r2 = await fixture.Search.SearchAsync(new SearchReq { Keywords = "txt", Recursive = true }, admin);
        await Assert.That(r2.Data!.Total).IsEqualTo(2);
    }

    [Test]
    public async Task SearchDatabaseAsync_Enforces_Meta_Password_For_Anonymous_Guest()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.AddIndexEntry("/docs", "a.txt");
        await fixture.AddMeta("/docs", password: "s3cret", pSub: true);

        var guest = new User { Id = 0, Username = "guest" };
        // 无密码或密码错误 → 排除。
        var denied = await fixture.Search.SearchAsync(new SearchReq { Keywords = "txt", Recursive = true }, guest);
        await Assert.That(denied.Data!.Total).IsEqualTo(0);

        var allowed = await fixture.Search.SearchAsync(
            new SearchReq { Keywords = "txt", Recursive = true, Password = "s3cret" }, guest);
        await Assert.That(allowed.Data!.Total).IsEqualTo(1);

        // 已登录身份无需密码。
        var admin = new User { Id = 2, Username = "p" };
        var free = await fixture.Search.SearchAsync(new SearchReq { Keywords = "txt", Recursive = true }, admin);
        await Assert.That(free.Data!.Total).IsEqualTo(1);
    }

    [Test]
    public async Task SearchDatabaseAsync_Applies_Directory_Own_Meta_To_Dir_Nodes()
    {
        // 镜像 Go isSearchNodeAccessible：目录节点以自身路径解析最近 Meta，
        // 否则挂在目录本身上的密码/隐藏 Meta 会被遗漏而泄漏目录节点。
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.AddIndexEntry("/docs", "secretdir", isDir: true);
        await fixture.AddMeta("/docs/secretdir", password: "s3cret", pSub: true);

        var guest = new User { Id = 0, Username = "guest" };

        var denied = await fixture.Search.SearchAsync(
            new SearchReq { Keywords = "secretdir", Recursive = true }, guest);
        await Assert.That(denied.Data!.Total).IsEqualTo(0);

        var allowed = await fixture.Search.SearchAsync(
            new SearchReq { Keywords = "secretdir", Recursive = true, Password = "s3cret" }, guest);
        await Assert.That(allowed.Data!.Total).IsEqualTo(1);
    }

    [Test]
    public async Task SearchDatabaseAsync_Recursive_Does_Not_Include_Sibling_Prefix_Path()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();
        await fixture.AddIndexEntry("/movies", "root-hit.mkv");
        await fixture.AddIndexEntry("/movies/album", "child-hit.mkv");
        await fixture.AddIndexEntry("/movies2", "outside-hit.mkv");

        var admin = new User { Id = 2, Username = "p" };
        var result = await fixture.Search.SearchAsync(
            new SearchReq { Parent = "/movies", Keywords = "hit", Recursive = true, PerPage = 50 },
            admin);

        await Assert.That(result.Data!.Total).IsEqualTo(2);
        await Assert.That(result.Data.Content.Select(n => n.Path).OrderBy(p => p))
            .IsEquivalentTo(new[] { "/movies/album/child-hit.mkv", "/movies/root-hit.mkv" });
    }

    // ---------------- 增量更新按父目录串行化（parent lock） ----------------

    [Test]
    public async Task Concurrent_Updates_To_Same_Parent_Are_Serialized()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();

        // 相同父目录的两次并发更新：若无 parent lock，两个上下文都会读到 existing=[]，
        // 各自插入同一条目并因唯一路径约束在 SaveChanges 抛错；锁应保证串行、无重复。
        var t1 = fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });
        var t2 = fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj> { new() { Name = "a.txt" } });
        await Task.WhenAll(t1, t2);

        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(1);
        await Assert.That(SearchService.UpdateLockCount).IsEqualTo(0); // 锁不泄漏
    }

    [Test]
    public async Task Update_Releases_Parent_Lock_Even_With_Empty_Diff()
    {
        await using var fixture = new Fixture();
        fixture.SetDatabaseBackend();

        // 空条目列表触发 diff 但无写入；锁在任何路径下都应被释放。
        await fixture.Hooks.PublishDirectoryUpdateAsync("/docs", new List<Obj>());
        await Assert.That(await fixture.Db().SearchIndex.CountAsync()).IsEqualTo(0);
        await Assert.That(SearchService.UpdateLockCount).IsEqualTo(0);
    }

    /// <summary>共享测试装置：内存 SQLite + DI 容器（scoped DbContext / SettingService + singleton hooks / FileSystemService）。</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly ServiceProvider _provider;
        private readonly DatabaseConfig _dbConfig = new();

        public SearchService Search { get; }
        public IObjsUpdateHooks Hooks { get; }

        public Fixture(string? pg = null)
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();

            var builder = new DbContextOptionsBuilder<OpenListDbContext>();
            if (pg == null) builder.UseSqlite(_conn);
            else
            {
                _dbConfig.Type = "postgres";
                builder.UseNpgsql(pg, o => o.MigrationsAssembly("OpenList.Migrations.Postgres"));
            }
            var opts = builder.Options;
            // EnsureCreated 需要先建表（含 x_search_index / x_settings）。
            using (var init = new OpenListDbContext(opts, _dbConfig))
                if (pg == null) init.Database.EnsureCreated();
                else
                {
                    init.Database.Migrate();
                    DbInitializer.MigrateSchemaAsync(init, true, default).GetAwaiter().GetResult();
                }

            var appConfig = new AppConfiguration
            {
                JwtSecret = "testsecret_testsecret_testsecret_",
                Database = _dbConfig,
            };

            var services = new ServiceCollection();
            services.AddSingleton(_dbConfig);
            services.AddScoped<OpenListDbContext>(_ => new OpenListDbContext(opts, _dbConfig));
            services.AddScoped<ISettingService>(sp =>
                new SettingService(sp.GetRequiredService<OpenListDbContext>(), appConfig));
            services.AddSingleton<IObjsUpdateHooks, ObjsUpdateHooks>();
            services.AddSingleton(sp =>
            {
                var mount = new MountService();
                mount.Root.Mount("/test", new MemoryFileSystem());
                return mount;
            });
            services.AddSingleton<IFileSystemService>(sp =>
                new FileSystemService(sp.GetRequiredService<MountService>(), null, null,
                    sp.GetService<IObjsUpdateHooks>()));
            _provider = services.BuildServiceProvider();

            Hooks = _provider.GetRequiredService<IObjsUpdateHooks>();
            Search = new SearchService(
                _provider.GetRequiredService<IFileSystemService>(),
                _provider.GetRequiredService<IServiceScopeFactory>(),
                Hooks);
        }

        /// <summary>写入设置项（无默认元信息时用 String 类型）。</summary>
        public Task SaveSetting(string key, string value) => SaveSetting(key, value, SettingValueType.String);

        public async Task SaveSetting(string key, string value, SettingValueType type)
        {
            using var scope = _provider.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<ISettingService>();
            await svc.SaveAsync([new SettingItem { Key = key, Value = value, Type = type }]);
        }

        public async Task<Resp<SettingItem>> GetSetting(string key)
        {
            using var scope = _provider.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<ISettingService>();
            return await svc.GetAsync(key);
        }

        /// <summary>切换到 database 后端并开启自动增量。</summary>
        public void SetDatabaseBackend()
        {
            SaveSetting("search_index", "database").GetAwaiter().GetResult();
            SaveSetting("auto_update_index", "true").GetAwaiter().GetResult();
            InitIndex();
        }

        /// <summary>写一条“已完成”进度并恢复（使增量门控放行，模拟上次成功构建后重启）。</summary>
        public void InitIndex()
        {
            SaveSetting("index_progress",
                """{"obj_count":0,"is_done":true,"covered_roots":["/"],"last_done_time":"2026-08-28T00:00:00+00:00","error":""}""")
                .GetAwaiter().GetResult();
            Search.InitIndexAsync().GetAwaiter().GetResult();
        }

        public OpenListDbContext Db()
        {
            var scope = _provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        }

        /// <summary>直接插入一条搜索索引条目（供访问控制过滤测试用）。</summary>
        public Task AddIndexEntry(string parent, string name, bool isDir = false, long size = 0)
        {
            var db = Db();
            db.SearchIndex.Add(new SearchIndexEntry
            {
                Parent = parent,
                Name = name,
                IsDir = isDir,
                Size = size,
                Path = parent == "/" ? "/" + name : parent + "/" + name,
                Type = 0,
            });
            return db.SaveChangesAsync();
        }

        /// <summary>直接插入一条路径元数据（可选隐藏/密码，供访问控制过滤测试用）。</summary>
        public Task AddMeta(string path, string? password = null, bool pSub = false,
            string? hide = null, bool hideSub = false)
        {
            var db = Db();
            var meta = new Meta
            {
                Path = path,
                Password = password,
                PSub = pSub,
                Hide = hide,
                HideSub = hideSub,
            };
            db.Metas.Add(meta);
            return db.SaveChangesAsync();
        }

        public ValueTask DisposeAsync()
        {
            _provider.Dispose();
            _conn.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
