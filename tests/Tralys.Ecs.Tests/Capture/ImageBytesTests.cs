using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Tralys.Ecs.Downstream.Fixture;

namespace Tralys.Ecs.Tests;

public sealed class ImageBytesTests
{
    static CaptureImage RoundTrip(CaptureImage image)
    {
        using var stream = new MemoryStream();
        image.Write(stream);
        stream.Position = 0;
        return CaptureImage.Read(stream, TestWorlds.Registry);
    }

    [Test]
    public async Task An_image_read_back_from_bytes_restores_as_the_original_does()
    {
        using var source = TestWorlds.Create();
        var root = source.Create();
        source.Set(root, new Position { X = 1 });
        source.Set(root, new Burning { Ticks = 4 });
        source.SetEnabled<Burning>(root, false);
        source.Add<Rare>(root);
        source.Set(root, new Dialog { Page = 6 });
        var stops = source.Buffers<int>().Allocate(2);
        source.Buffers<int>().Get(stops)[1] = 9;
        source.Set(root, new Route { Stops = stops });
        source.Add<Npc>(root);
        var outsider = source.Create();
        source.Set(outsider, new Health { Value = 41 });
        source.Set(root, new Link { Target = outsider });
        var child = source.Create();
        source.Set(child, new Health { Value = 3 });
        source.SetParent(child, root);
        source.Relate(child, root, new Owes { Amount = 5 });
        source.EffectRows(child).Set(new Effect { Kind = 2, Stacks = 3 });
        var parked = source.Create();
        source.Set(parked, new Position { X = 8 });
        source.SetParent(parked, root);
        source.Detach(parked);
        var outside = new Outside();
        var image = source.Capture(
            [root],
            new CaptureOptions { Boundary = outside, Translator = outside }
        );

        var read = RoundTrip(image);
        using var fromImage = TestWorlds.Create();
        using var fromBytes = TestWorlds.Create();
        var expected = fromImage.Restore(image).Map(root);
        var restored = fromBytes.Restore(read).Map(root);
        await Assert.That(read.ExternalRefs.ToArray()).IsEquivalentTo(image.ExternalRefs.ToArray());

        await Assert
            .That(
                CaptureImage.Compare(fromImage.Capture([expected]), fromBytes.Capture([restored]))
            )
            .IsEmpty();
        await Assert
            .That((fromBytes.HasStored<Burning>(restored), fromBytes.Has<Burning>(restored)))
            .IsEqualTo((true, false));
    }

    sealed class Outside : ICaptureBoundary, IExternalRefTranslator
    {
        public bool Include(WorldReader world, Entity candidate) => !world.Has<Health>(candidate);

        public ExternalRef Translate(WorldReader world, Entity outside) =>
            new((ulong)world.Get<Health>(outside).Value);
    }

    static CaptureImage With(
        CaptureImage image,
        Entity[]? sources = null,
        CapturePage[]? pages = null,
        ParentLink[]? parents = null,
        byte[][]? buffers = null,
        RelationRecord[]? relations = null,
        RowRecord[]? rows = null
    ) =>
        new(
            image.Registry,
            sources ?? image.Sources,
            pages ?? image.Pages,
            image.Sparse,
            image.Tags,
            relations ?? image.Relations,
            parents ?? image.Parents,
            rows ?? image.Rows,
            buffers ?? image.Buffers,
            image.Externals
        );

    static CapturePage Page(
        CapturePage page,
        int[]? types = null,
        int[]? columnTypes = null,
        Array[]? columns = null,
        bool? detached = null,
        bool[]? detachedSelf = null
    ) =>
        new(
            detached ?? page.Detached,
            types ?? page.Types,
            columnTypes ?? page.ColumnTypes,
            columns ?? page.Columns,
            page.EnableTypes,
            page.Enabled,
            page.Locals,
            detachedSelf ?? page.DetachedSelf
        );

    static CapturePage Edited<T>(CapturePage page, Func<T, T> edit)
        where T : struct
    {
        var at = Array.IndexOf(page.ColumnTypes, TestWorlds.Registry.Get<T>().Index);
        var columns = (Array[])page.Columns.Clone();
        var values = (T[])page.Columns[at].Clone();
        values[0] = edit(values[0]);
        columns[at] = values;
        return Page(page, columns: columns);
    }

    [Test]
    public async Task Read_refuses_an_image_that_restore_could_not_apply()
    {
        using var world = TestWorlds.Create();
        var root = world.Create();
        world.Set(root, new Clock { Tick = 1 });
        var child = world.Create();
        world.Set(child, new Position { X = 2 });
        world.SetParent(child, root);
        world.Set(root, new Link { Target = child });
        world.Set(root, new Route { Stops = world.Buffers<int>().Allocate(2) });
        var image = world.Capture([root]);
        var holder = world.Create();
        world.Set(holder, new Roster { Members = world.Buffers<Entity>().Allocate(1) });
        var roster = world.Capture([holder]);
        var ally = world.Create();
        world.Relate<AlliedWith>(ally, holder);
        world.SeatRows(ally).Set(new Seat { Slot = 3 });
        var allied = world.Capture([ally, holder]);
        var signer = world.Create();
        world.Relate(signer, ally, new Pact { Weight = 1 });
        var signed = world.Capture([signer, ally]);
        var pacts = signed.Relations.Single(r => r.Type == TestWorlds.Registry.IndexOf<Pact>());
        var pact = allied.Relations[0];
        var seats = allied.Rows[0];
        var clock = TestWorlds.Registry.Get<Clock>().Index;
        var position = TestWorlds.Registry.Get<Position>().Index;
        var held = Array.FindIndex(image.Pages, p => p.Types.Contains(clock));
        var other = Array.FindIndex(image.Pages, p => p.Types.Contains(position));
        CapturePage[] Swap(int at, CapturePage page)
        {
            var pages = (CapturePage[])image.Pages.Clone();
            pages[at] = page;
            return pages;
        }
        var stray = image.Pages[held];

        CaptureImage[] corrupt =
        [
            With(
                image,
                pages: Swap(
                    held,
                    Page(
                        stray,
                        columnTypes: [.. stray.ColumnTypes.Skip(1)],
                        columns: [.. stray.Columns.Skip(1)]
                    )
                )
            ),
            With(image, sources: [.. image.Sources, new Entity(90, 1)]),
            With(image, pages: [.. image.Pages, image.Pages[other]]),
            With(
                image,
                pages: Swap(held, Edited<Link>(stray, l => l with { Target = ImageRef.Local(99) }))
            ),
            With(image, parents: [new ParentLink(1, ImageRef.Local(99))]),
            With(
                image,
                pages: Swap(
                    held,
                    Edited<Route>(
                        stray,
                        r =>
                        {
                            var route = r;
                            ImageRef.SetBuffer(ref Unsafe.As<Route, byte>(ref route), 0, 9);
                            return route;
                        }
                    )
                )
            ),
            With(image, buffers: [new byte[3]]),
            With(
                image,
                pages: Swap(
                    other,
                    Page(
                        image.Pages[other],
                        types: [.. image.Pages[other].Types, clock],
                        columnTypes: [.. image.Pages[other].ColumnTypes, clock],
                        columns: [.. image.Pages[other].Columns, new Clock[1]]
                    )
                )
            ),
            With(image, pages: Swap(held, Page(stray, detached: true, detachedSelf: []))),
            With(
                roster,
                buffers: [MemoryMarshal.AsBytes(new[] { ImageRef.Local(99) }.AsSpan()).ToArray()]
            ),
            With(
                allied,
                relations:
                [
                    pact with
                    {
                        Sources = [pact.Sources[0]],
                        Targets = [pact.Targets[0]],
                        Payloads = new AlliedWith[1],
                    },
                ]
            ),
            With(
                signed,
                relations:
                [
                    pacts with
                    {
                        Payloads = new[]
                        {
                            new Pact { Weight = 1 },
                            new Pact { Weight = 2 },
                        },
                    },
                ]
            ),
            With(allied, rows: [seats with { Values = new[] { new Seat { Slot = 64 } } }]),
        ];

        RoundTrip(image);
        RoundTrip(roster);
        RoundTrip(allied);
        RoundTrip(signed);
        var accepted = new List<int>();
        for (var c = 0; c < corrupt.Length; c++)
        {
            using var stream = new MemoryStream();
            corrupt[c].Write(stream);
            stream.Position = 0;
            try
            {
                CaptureImage.Read(stream, TestWorlds.Registry);
                accepted.Add(c);
            }
            catch (InvalidDataException) { }
        }

        await Assert.That(accepted).IsEmpty();
    }

    [Test]
    public async Task Bytes_whose_type_changed_schema_version_or_layout_are_refused()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Position { X = 1 });
        using var stream = new MemoryStream();
        world.Capture([entity]).Write(stream);
        var bytes = stream.ToArray();
        var name = Encoding.UTF8.GetBytes(TestWorlds.Registry.Get<Position>().Name);
        var version = bytes.AsSpan().IndexOf(name) + name.Length;

        var otherVersion = (byte[])bytes.Clone();
        otherVersion[version]++;
        var otherShape = (byte[])bytes.Clone();
        otherShape[version + sizeof(int)]++;

        await Assert
            .That(() => CaptureImage.Read(new MemoryStream(otherVersion), TestWorlds.Registry))
            .Throws<InvalidDataException>();
        await Assert
            .That(() => CaptureImage.Read(new MemoryStream(otherShape), TestWorlds.Registry))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task A_field_moved_to_another_offset_changes_the_shape()
    {
        static ulong ShapeWithYAt(int offset) =>
            CaptureFormat.Shape(
                ComponentDescriptor.Create<Position>(
                    new Generated.ComponentInfo
                    {
                        Name = "Moved",
                        Fields =
                        [
                            new("X", 0, sizeof(float), "float", default, []),
                            new("Y", offset, sizeof(float), "float", default, []),
                        ],
                    }
                )
            );

        await Assert.That(ShapeWithYAt(8)).IsNotEqualTo(ShapeWithYAt(4));
    }

    [Test]
    public async Task An_entity_that_lost_a_requirement_after_its_add_reads_back()
    {
        using var source = TestWorlds.Create();
        var entity = source.Create();
        source.Set(entity, new Position());
        source.Set(entity, new Anchored { Length = 1 });
        source.Remove<Position>(entity);

        using var target = TestWorlds.Create();
        var restored = target.Restore(RoundTrip(source.Capture([entity]))).Map(entity);

        await Assert
            .That((target.Has<Anchored>(restored), target.Has<Position>(restored)))
            .IsEqualTo((true, false));
    }

    static GZipStream Unseekable(ReadOnlySpan<byte> bytes)
    {
        var zipped = new MemoryStream();
        using (var zip = new GZipStream(zipped, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(bytes);
        zipped.Position = 0;
        return new GZipStream(zipped, CompressionMode.Decompress);
    }

    [Test]
    public async Task Images_in_one_stream_that_cannot_seek_read_back_one_at_a_time()
    {
        using var source = TestWorlds.Create();
        var first = source.Create();
        source.Set(first, new Position { X = 3 });
        var second = source.Create();
        source.Set(second, new Position { X = 4 });
        using var bytes = new MemoryStream();
        source.Capture([first]).Write(bytes);
        source.Capture([second]).Write(bytes);
        using var stream = Unseekable(bytes.ToArray());

        var firstRead = CaptureImage.Read(stream, TestWorlds.Registry);
        var secondRead = CaptureImage.Read(stream, TestWorlds.Registry);
        using var target = TestWorlds.Create();
        float X(CaptureImage image, Entity entity) =>
            target.Get<Position>(target.Restore(image).Map(entity)).X;

        await Assert.That((X(firstRead, first), X(secondRead, second))).IsEqualTo((3f, 4f));
    }

    [Test]
    public async Task An_image_cut_short_in_a_stream_that_cannot_seek_is_refused()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Position { X = 1 });
        using var bytes = new MemoryStream();
        world.Capture([entity]).Write(bytes);
        using var stream = Unseekable(bytes.ToArray().AsSpan()[..^1]);

        await Assert
            .That(() => CaptureImage.Read(stream, TestWorlds.Registry))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task An_image_holding_a_managed_component_has_no_byte_form()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Label { Text = "sign" });

        await Assert
            .That(() => world.Capture([entity]).Write(new MemoryStream()))
            .Throws<NotSupportedException>();
    }
}
