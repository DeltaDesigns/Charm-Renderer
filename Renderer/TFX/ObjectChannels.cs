using Tiger;
using Tiger.Schema;
using Tiger.Schema.Entity;
using Tiger.Schema.Investment;
using Tiger.Schema.Shaders;
using Vector4 = System.Numerics.Vector4;

namespace Charm.Renderer;

public class ObjectChannels
{
    public ObservableDictionary<uint, EditableVector4> Channels = new();

    public ObjectChannels()
    {
    }

    public ObjectChannels(Entity entity)
    {
        AddObjectChannels(entity);
    }

    public ObjectChannels(InventoryItem item)
    {
        AddObjectChannels(item);
    }

    public void AddObjectChannels(Entity entity)
    {
        var parts = entity.Load(ExportDetailLevel.MostDetailed, LoadLevel.Minimal);
        parts.AddRange(entity.GetEntityChildren()?.SelectMany(x => x.Load(ExportDetailLevel.MostDetailed, LoadLevel.Minimal)).ToList());
        GetObjectChannels(parts);

        SetChannelDefaults();

        // just resets them all to actually make the entity appear properly
        switch (entity.Hash.Hash32)
        {
            case 0x80A817B5: // Koregos
            case 0x80A80BD8: // Koregos
            case 0x80E367F2: // Koregos
            case 0x80E28227: // Mega Witness
            case 0x80E2589D: // Mega Witness
                ResetAllChannels(Vector4.Zero);
                break;
        }
    }

    public void AddObjectChannels(InventoryItem item)
    {
        List<Entity> entities = Investment.Get().GetEntitiesFromHash(item);
        List<DynamicMeshPart> parts = new List<DynamicMeshPart>();
        foreach (var entity in entities)
        {
            parts.AddRange(entity.Load(Tiger.Schema.ExportDetailLevel.MostDetailed, LoadLevel.Minimal));
        }

        GetObjectChannels(parts);

        if (item.IsGhost)
        {
            ResetAllChannels(Vector4.Zero);
            SetObjectChannel(0x14BDBC8F, 5f);
        }

        SetObjectChannel("damage_type",
            item.GetDamageType() switch
            {
                DestinyDamageTypeEnum.Kinetic => 0.0f,
                DestinyDamageTypeEnum.Solar => 1.0f,
                DestinyDamageTypeEnum.Arc => 2.0f,
                DestinyDamageTypeEnum.Void => 3.0f,
                DestinyDamageTypeEnum.Stasis => 5.0f,
                DestinyDamageTypeEnum.Strand => 6.0f,
                _ => 0.0f
            });

        SetChannelDefaults();
    }

    public void SetObjectChannel(uint hash, float value)
    {
        SetObjectChannel(hash, new Vector4(value));
    }

    public void SetObjectChannel(string name, float value)
    {
        SetObjectChannel(Helpers.Fnv1a32(name), new Vector4(value));
    }

    public void SetObjectChannel(uint hash, Vector4 value)
    {
        if (!Channels.TryGetValue(hash, out var temp))
            return;

        Channels[hash] = new EditableVector4(value, temp.VectorType);
    }

    private void GetObjectChannels(List<DynamicMeshPart> parts)
    {
        foreach (var part in parts)
        {
            UpdateChannels(part.Material);
        }
    }

    // todo, this only adds from the given material, it doesnt remove if the given replacement material has different hashes
    public void UpdateChannels(Material material)
    {
        var opcodes = TfxBytecodeOp.ParseAll(material.Pixel.TFX_Bytecode);
        opcodes.AddRange(TfxBytecodeOp.ParseAll(material.Vertex.TFX_Bytecode));

        for (int i = 0; i < opcodes.Count; i++)
        {
            var op = opcodes[i];
            if (op.op == TfxBytecode.PopOutput || i + 1 >= opcodes.Count)
                continue;

            var nextOp = opcodes[i + 1];

            if (op.op == TfxBytecode.PushObjectChannelVector)
            {
                var hash = ((TfxDataUint)op.data).value;
                bool isFloat = (nextOp.op == TfxBytecode.PermuteAllX)
                    || (nextOp.op == TfxBytecode.Permute && ((TfxData1Byte)(nextOp.data)).value == 0b00_00_00_00);

                Vector4 val = Vector4.One;
                try
                {
                    Channels.TryAdd(hash, new(val, isFloat ? EditableVector4.VectorInputType.Float : EditableVector4.VectorInputType.Vec4));
                }
                catch { }
            }
        }
    }

    public void SetChannelDefaults()
    {
        SetObjectChannel("is_garbage", 0f);
        SetObjectChannel("damage_reaction", 0f);
        SetObjectChannel("dissolve", 0f);
        SetObjectChannel("blink", 0f);
        SetObjectChannel("shield_intensity", 0f);
        SetObjectChannel("tear_intensity", 0f);
        SetObjectChannel(2812804675, Vector4.Zero); // interpolated_world_position
        SetObjectChannel(2046642570, Vector4.Zero); // parent.fp_iron_sight
        SetObjectChannel(286711233, Vector4.Zero); // hydra shield
        SetObjectChannel(2786922960, Vector4.Zero); // belmon shield
        SetObjectChannel(0xFB9CD72C, Vector4.Zero); // trials metal color
        SetObjectChannel(0x0B319FE0, Vector4.Zero);
        SetObjectChannel(0x9D89CA9C, Vector4.Zero); // fake eye shadow

        // Taken/Taken Champion related
        SetObjectChannel(0x9A07EC23, Vector4.Zero);
        SetObjectChannel(0xF198ED08, Vector4.Zero);
        SetObjectChannel(0x8B689EA3, Vector4.Zero);
        SetObjectChannel(0xF5C6019F, Vector4.Zero);
        SetObjectChannel(0x594EDD4B, Vector4.Zero);
        SetObjectChannel(0x7C0D0F3C, Vector4.Zero);

        SetObjectChannel(0x50A9729D, Vector4.Zero); // Subjugator enrage
        SetObjectChannel(0x196454FE, Vector4.Zero); // Subjugator enrage

        SetObjectChannel(0xAD512BFA, Vector4.Zero);
        SetObjectChannel(0x7E929993, Vector4.Zero); // Rhulk enrage

        SetObjectChannel(0x8B16FB15, 0f);
        SetObjectChannel(0x3A16369C, 0f);
        SetObjectChannel(0x64C24EBB, 0f);
        SetObjectChannel(0x44859892, 0f);
        SetObjectChannel(0xADA8EE58, 0f);
        SetObjectChannel(0x4BD9F2B8, 0f);
        SetObjectChannel(0x50BC8D0A, 0f);
        SetObjectChannel("recoil_fraction", 0f);
        SetObjectChannel("firing_ramp", 0f);
        SetObjectChannel("weapon_firing", 0f);
        SetObjectChannel("perk_fire", 0f);

        // hair related
        SetObjectChannel("head_acceleration", 0f);
        SetObjectChannel(0x18FBF98E, 0f);
        SetObjectChannel(0xB15C7521, 0f);
        SetObjectChannel(0xCD6FA091, 0f);

        // touch of malice
        SetObjectChannel("cloth_movement", 0f);
        SetObjectChannel("cloth_lr", 0f);
        SetObjectChannel(0x69DF07E0, 0f);
        SetObjectChannel(0xABAE71E1, 0f);
        SetObjectChannel(0xA13F8670, 0f);
        SetObjectChannel(0x1FE35734, 0f);
        SetObjectChannel(0xB098C0D1, 0f);
        SetObjectChannel(0x2EBE1155, 0f);

        // meatball
        SetObjectChannel(0x7C82925B, 0f);
        SetObjectChannel(0x597CA63, 0f);

        // psion squishy head
        SetObjectChannel("membrane_pulse", 0f);
        SetObjectChannel("head_interpolated", 0f);
    }

    public void ResetAllChannels()
    {
        foreach (var channel in Channels.Values)
        {
            channel.Reset(Vector4.One);
        }
    }

    public void ResetAllChannels(Vector4 vec)
    {
        foreach (var channel in Channels.Values)
        {
            channel.Reset(vec);
        }
    }
}
