using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using EarthStream.Core.Buildings;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Buildings;

/// <summary>
/// Meshes made while the game runs (design 11 §3): a part of the game's shared mesh buffers reserved before they are
/// built, and a fixed set of part models whose offsets point into it.
/// </summary>
/// <remarks>
/// The shared buffers cannot grow, but <c>PartModel.WriteInstancesToGpu</c> reads a mesh's offsets and index count every
/// frame. So a block's bytes are copied into free space inside the frame's own command buffer, at most
/// <see cref="SliceBytes"/> a frame, and the block may be drawn from the frame after its last byte. Space and slot of a
/// removed block are reused only when no frame in flight can still read them. The buffer handles are read fresh each
/// time: switching ray tracing replaces both buffers and copies their content.
/// Main thread only. An error in the frame hook stops the arena for the session (<see cref="Failed"/>).
/// </remarks>
internal static class MeshArena
{
    private const string HarmonyId = "earthstream.mesharena";
    public const int SliceBytes = 1 << 20;
    private const double VertexShare = 0.8; // measured: about 4.4 bytes of vertices to 1 of indices

    public enum BlockState { Queued, Copying, Live, Retired }

    public sealed class Block
    {
        internal Slot Slot = null!;
        internal Slot? RoofSlot;
        internal MeshVertex[] Vertices = [];
        internal uint[] Indices = [];
        internal long VertexAt, IndexAt, Copied, RetiredAt;
        public BlockState State { get; internal set; }
        /// <summary>Adds instances of this block; valid only while <see cref="State"/> is Live.</summary>
        public PartModel Model => Slot.Model;
        /// <summary>The roofs, when the block was added with them apart; null = they are in <see cref="Model"/>.</summary>
        public PartModel? Roofs => RoofSlot?.Model;
        /// <summary>The texture the roofs are drawn with from this frame on.</summary>
        public int RoofTexture { set => SetHandle!(RoofSlot!.Texture!, value); }
        public long Bytes { get; internal set; }
    }

    internal sealed class Slot
    {
        public required PartModel Model;
        public required DeviceMeshInterleaved Mesh;
        public required MeshReference Reference;
        public TextureReference? Texture; // roof slots: the slot's own, its handle set by whoever draws
    }

    private static Harmony? _harmony;
    private static long _vertexBase, _indexBase;
    private static RangeAllocator? _vertices, _indices;
    private static readonly Stack<Slot> FreeSlots = new(), FreeRoofSlots = new();
    private static Action<TextureReference, int>? SetHandle;
    private static readonly Queue<Block> Uploads = new();
    private static readonly Queue<Block> Retired = new();
    private static BufferEx[]? _staging;
    private static MappedMemory[]? _memory;
    private static long _frame;

    public static bool Ready => _vertices != null && !Failed;
    public static bool Failed { get; private set; }
    public static long UsedBytes => (_vertices?.Used ?? 0) + (_indices?.Used ?? 0);
    public static long CapacityBytes => (_vertices?.Capacity ?? 0) + (_indices?.Capacity ?? 0);
    public static int Pending => Uploads.Count;

    /// <summary>How full the fuller of the two buffers is, 0..1, without <paramref name="leaving"/> bytes that are about to go.</summary>
    public static double Fill(long leaving) => Ready
        ? Math.Max(_vertices!.Used / (double)_vertices.Capacity, _indices!.Used / (double)_indices.Capacity) - leaving / (double)CapacityBytes : 0;
    public static int Blocks => _vertices?.Ranges ?? 0;

    /// <summary>
    /// Reserves the space and makes the slots. Only from a <c>ModLibrary.Bind</c> prefix: later the shared buffers have
    /// their final size. False (and nothing reserved) when the game is past that point or has changed.
    /// </summary>
    /// <param name="roof">The material of roofs with a texture of their own; null = none.</param>
    public static bool Reserve(int megabytes, int slots, PbrMaterialReference material, PbrMaterialReference? roof = null)
    {
        if (_vertices != null || megabytes <= 0) return _vertices != null;
        if (DeviceMeshInterleaved.Shared.IsBuilt)
        {
            Log.Error("Mesh arena: the shared mesh buffer is already built; no space reserved.");
            return false;
        }
        MethodInfo? preRender = AccessTools.DeclaredMethod(typeof(PlanetRenderer), nameof(PlanetRenderer.OnPreRender),
            [typeof(ReadOnlySpan<IViewport>), typeof(CommandBuffer), typeof(int)]);
        if (preRender == null)
        {
            Log.Error("Mesh arena: PlanetRenderer.OnPreRender not found; no space reserved.");
            return false;
        }
        long total = (long)megabytes << 20;
        var vertices = new RangeAllocator((long)(total * VertexShare), MeshVertex.Size);
        var indices = new RangeAllocator(total - vertices.Capacity, sizeof(uint) * 3);
        // The draw command counts in whole vertices and indices, so the space starts on a multiple of each.
        _vertexBase = Claim(ref DeviceMeshInterleaved.Shared.RunningVertexBufferSize, vertices.Capacity, MeshVertex.Size);
        _indexBase = Claim(ref DeviceMeshInterleaved.Shared.RunningIndexBufferSize, indices.Capacity, sizeof(uint));
        for (int i = 0; i < slots; i++) FreeSlots.Push(MakeSlot($"EarthStream_Arena{i}", material));
        if (roof != null)
        {
            MethodInfo? setter = AccessTools.PropertySetter(typeof(TextureReference), nameof(TextureReference.BindlessHandle));
            if (setter == null) Log.Warning("Mesh arena: TextureReference.BindlessHandle has no setter in this game build; no photo roofs.");
            else
            {
                SetHandle = AccessTools.MethodDelegate<Action<TextureReference, int>>(setter);
                for (int i = 0; i < slots; i++)
                {
                    var texture = new TextureReference { Id = $"EarthStream_RoofPhoto{i}" };
                    Slot slot = MakeSlot($"EarthStream_ArenaRoof{i}", new PbrMaterialReference
                    {
                        Id = $"EarthStream_Roof{i}",
                        DiffuseReference = new DataReference<TextureReference> { Value = texture },
                        NormalReference = roof.NormalReference,
                        PBRMap = roof.PBRMap,
                    });
                    slot.Texture = texture;
                    FreeRoofSlots.Push(slot);
                }
            }
        }
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(preRender, prefix: new HarmonyMethod(typeof(MeshArena), nameof(OnPreRenderPrefix)));
        (_vertices, _indices) = (vertices, indices);
        Log.Info($"Mesh arena: {megabytes} MB reserved in the shared mesh buffers ({vertices.Capacity >> 20} MB vertices, {indices.Capacity >> 20} MB indices), {slots} slots.");
        return true;
    }

    public static void Shutdown()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        Failed = true; // the buffers belong to the game; staging goes with the device
    }

    /// <summary>Adds <paramref name="size"/> bytes to one of the game's running totals; where they start.</summary>
    private static long Claim(ref uint running, long size, int alignment)
    {
        while (true)
        {
            uint before = Volatile.Read(ref running);
            long at = (before + alignment - 1L) / alignment * alignment;
            uint after = checked((uint)(at + size));
            if (Interlocked.CompareExchange(ref running, after, before) == before) return at;
        }
    }

    /// <summary>Roofs can be drawn with a texture of their own.</summary>
    public static bool HasRoofs => SetHandle != null;

    private static Slot MakeSlot(string id, PbrMaterialReference material)
    {
        // Not built by its constructor: that wants host vertices and would claim space of its own.
        var mesh = (DeviceMeshInterleaved)RuntimeHelpers.GetUninitializedObject(typeof(DeviceMeshInterleaved));
        mesh.HasNormal = mesh.HasUV = true;
        mesh.VertexStride = ByteSize.Of(MeshVertex.Size);
        mesh.IndicesStride = ByteSize.Of(sizeof(uint));
        mesh.IndexType = VkIndexType.UInt32;
        var reference = new MeshReference { Id = id, Simple = false, Interleaved = true, DeviceMeshesInterleaved = [mesh] };
        var template = new PartModelModule.Template
        {
            Key = id, // before anything reads Hash
            Mesh = new DataReference<MeshReference> { Value = reference },
            Material = new DataReference<PbrMaterialReference> { Value = material },
            RayTracing = PartModelModule.RaytracingMode.Disabled,
            ShadowCaster = true,
        };
        return new Slot { Model = PartModel.Get(template), Mesh = mesh, Reference = reference };
    }

    /// <summary>
    /// Queues a block for upload; null when there is no room or no slot (the caller drops something or draws less).
    /// The arrays are read until the block is live and must not change.
    /// </summary>
    /// <param name="radius">Largest distance of a vertex from the block's origin, for shadow culling.</param>
    /// <param name="roofStart">Index from which on the triangles are roofs with a texture of their own; -1 = none.</param>
    public static Block? TryAdd(MeshVertex[] vertices, uint[] indices, double radius, int roofStart = -1)
    {
        bool roofs = roofStart >= 0 && roofStart < indices.Length;
        if (roofs && FreeRoofSlots.Count == 0) return null;
        if (!Ready || FreeSlots.Count == 0 || indices.Length == 0) return null;
        long v = _vertices!.Allocate((long)vertices.Length * MeshVertex.Size);
        if (v < 0) return null;
        long n = _indices!.Allocate((long)indices.Length * sizeof(uint));
        if (n < 0)
        {
            _vertices.Free(v);
            return null;
        }
        Slot slot = FreeSlots.Pop();
        Slot? roofSlot = roofs ? FreeRoofSlots.Pop() : null;
        int walls = roofs ? roofStart : indices.Length;
        Point(slot, 0, walls);
        if (roofSlot != null) Point(roofSlot, walls, indices.Length - walls);
        var block = new Block
        {
            Slot = slot, RoofSlot = roofSlot, Vertices = vertices, Indices = indices, VertexAt = v, IndexAt = n,
            Bytes = (long)vertices.Length * MeshVertex.Size + (long)indices.Length * sizeof(uint),
        };
        Uploads.Enqueue(block);
        return block;

        void Point(Slot to, int first, int count)
        {
            to.Mesh.VerticesOffset = ByteSize.Of(_vertexBase + v);
            to.Mesh.VerticesSize = ByteSize.Of((long)vertices.Length * MeshVertex.Size);
            to.Mesh.IndicesOffset = ByteSize.Of(_indexBase + n + (long)first * sizeof(uint));
            to.Mesh.IndicesSize = ByteSize.Of((long)count * sizeof(uint));
            to.Mesh.IndexCount = count;
            to.Reference.BoundingSphereRadius = to.Reference.BoundsRadius = radius;
        }
    }

    /// <summary>Takes a block away; the caller must not add instances of it again.</summary>
    public static void Remove(Block block)
    {
        if (block.State == BlockState.Retired) return;
        block.State = BlockState.Retired;
        block.RetiredAt = _frame;
        block.Vertices = [];
        block.Indices = [];
        Retired.Enqueue(block);
    }

    private static void OnPreRenderPrefix(CommandBuffer commandBuffer, int frameIndex)
    {
        if (Failed) return;
        using var probe = FrameProbe.Time(FrameProbe.Section.Buildings);
        try
        {
            Record(commandBuffer, frameIndex);
            RoofTextures.Record(commandBuffer, frameIndex);
        }
        catch (Exception ex)
        {
            Failed = true;
            Log.Error($"Mesh arena: the frame hook threw; buildings made at run time are off for this session. {ex}");
        }
    }

    private static void Record(CommandBuffer commandBuffer, int frameIndex)
    {
        _frame++;
        global::Core.Renderer renderer = Program.GetRenderer();
        // Instances were added before this hook, so a block removed in frame f may be read by f itself.
        while (Retired.TryPeek(out Block? old) && _frame - old.RetiredAt > renderer.MaxFramesInFlight + 1)
        {
            Retired.Dequeue();
            _vertices!.Free(old.VertexAt);
            _indices!.Free(old.IndexAt);
            FreeSlots.Push(old.Slot);
            if (old.RoofSlot != null) FreeRoofSlots.Push(old.RoofSlot);
        }
        while (Uploads.TryPeek(out Block? gone) && gone.State == BlockState.Retired) Uploads.Dequeue();
        if (!Uploads.TryPeek(out _)) return;
        EnsureStaging(renderer);

        BufferEx staging = _staging![frameIndex];
        Span<byte> room = _memory![frameIndex].AsSpan();
        int used = 0;
        while (used < SliceBytes && Uploads.TryPeek(out Block? block))
        {
            if (block.State == BlockState.Retired)
            {
                Uploads.Dequeue();
                continue;
            }
            block.State = BlockState.Copying;
            ReadOnlySpan<byte> v = MemoryMarshal.AsBytes(block.Vertices.AsSpan());
            ReadOnlySpan<byte> n = MemoryMarshal.AsBytes(block.Indices.AsSpan());
            bool inVertices = block.Copied < v.Length;
            ReadOnlySpan<byte> rest = inVertices ? v[(int)block.Copied..] : n[(int)(block.Copied - v.Length)..];
            rest = rest[..Math.Min(rest.Length, SliceBytes - used)];
            rest.CopyTo(room[used..]);
            long to = inVertices ? _vertexBase + block.VertexAt + block.Copied : _indexBase + block.IndexAt + block.Copied - v.Length;
            commandBuffer.CopyBuffer(staging.VkBuffer,
                inVertices ? DeviceMeshInterleaved.Shared.VertexAllocation.VkBuffer : DeviceMeshInterleaved.Shared.IndexAllocation.VkBuffer,
                new VkBufferCopy { SrcOffset = ByteSize.Of(used), DstOffset = ByteSize.Of(to), Size = ByteSize.Of(rest.Length) });
            used += rest.Length;
            block.Copied += rest.Length;
            if (block.Copied < v.Length + (long)n.Length) continue;
            Uploads.Dequeue();
            block.State = BlockState.Live; // instances are added earlier in a frame than this, so first drawn in the next
            block.Vertices = [];
            block.Indices = [];
        }
        var barrier = new VkMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.VertexAttributeReadBit | VkAccessFlags.IndexReadBit | VkAccessFlags.ShaderReadBit,
        };
        commandBuffer.PipelineBarrier(VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.VertexInputBit | VkPipelineStageFlags.VertexShaderBit | VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None, new ReadOnlySpan<VkMemoryBarrier>(in barrier), default, default);
    }

    private static void EnsureStaging(global::Core.Renderer renderer)
    {
        if (_staging != null) return;
        var buffers = new BufferEx[renderer.MaxFramesInFlight];
        var memory = new MappedMemory[buffers.Length];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
            {
                Name = $"EarthStream_ArenaStaging{i}",
                BufferSize = ByteSize.Of(SliceBytes),
                BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
            });
            memory[i] = buffers[i].Map();
        }
        (_staging, _memory) = (buffers, memory);
    }
}
