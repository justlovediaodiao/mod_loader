using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Dnss;

internal readonly record struct TtlField(int Offset, uint Ttl);

internal sealed class Question
{
    public required ushort Id { get; init; }
    public required ushort Flags { get; init; }
    /// <summary>Lowercase ASCII domain name without a trailing dot.</summary>
    public required string Name { get; init; }
    public required ushort Type { get; init; }
    public required ushort Class { get; init; }
    /// <summary>Uncompressed question section: QNAME + QTYPE + QCLASS, original case preserved.</summary>
    public required byte[] Wire { get; init; }

    public bool Rd => (Flags & 0x0100) != 0;
    public bool Cd => (Flags & 0x0010) != 0;
}

internal struct DnsRecord
{
    public string Owner;
    public byte[] OwnerWire;
    public ushort Type;
    public ushort Class;
    public uint Ttl;
    public int TtlOffset;
    public int RDataOffset;
    public int RDataLength;
    public string? CnameTarget;
    public byte[]? CnameTargetWire;
    public IPAddress? Address;
}

internal sealed class ParsedUpstream
{
    public required byte RCode { get; init; }
    public required DnsRecord[] Answers { get; init; }
    public required TtlField[] TtlFields { get; init; }
}

internal static class DnsWire
{
    public const ushort TypeA = 1;
    public const ushort TypeCname = 5;
    public const ushort TypeAaaa = 28;
    public const ushort TypeOpt = 41;
    public const ushort ClassIn = 1;
    public const byte RCodeNoError = 0;
    public const byte RCodeServFail = 2;
    public const byte RCodeNxDomain = 3;
    public const uint DefaultTtl = 300;
    public const int MaxCnameHops = 16;

    public static bool TryParseQuery(ReadOnlySpan<byte> packet, out Question? question, out string error)
    {
        question = null;
        if (packet.Length < 12)
        {
            error = "short packet";
            return false;
        }

        var id = BinaryPrimitives.ReadUInt16BigEndian(packet);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((flags & 0x8000) != 0)
        {
            error = "not a query";
            return false;
        }

        if (((flags >> 11) & 0xF) != 0)
        {
            error = "unsupported opcode";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16BigEndian(packet[4..]) != 1)
        {
            error = "qdcount != 1";
            return false;
        }

        // A client query's QNAME must not use compression: copying it into a new
        // message with a different header layout would change pointer targets.
        if (!TryReadName(packet, 12, allowCompression: false, out var next, out var name, out var nameWire, out error))
        {
            return false;
        }

        if (!ValidateQName(nameWire, out error))
        {
            return false;
        }

        if (next + 4 > packet.Length)
        {
            error = "short question";
            return false;
        }

        var qtype = BinaryPrimitives.ReadUInt16BigEndian(packet[next..]);
        var qclass = BinaryPrimitives.ReadUInt16BigEndian(packet[(next + 2)..]);
        if (qclass != ClassIn)
        {
            error = $"unsupported qclass {qclass}";
            return false;
        }

        var wire = new byte[nameWire.Length + 4];
        nameWire.CopyTo(wire, 0);
        BinaryPrimitives.WriteUInt16BigEndian(wire.AsSpan(nameWire.Length), qtype);
        BinaryPrimitives.WriteUInt16BigEndian(wire.AsSpan(nameWire.Length + 2), qclass);
        question = new Question
        {
            Id = id,
            Flags = flags,
            Name = name,
            Type = qtype,
            Class = qclass,
            Wire = wire,
        };
        error = "";
        return true;
    }

    public static int BuildUpstreamQuery(Span<byte> dest, Question question, ushort id)
    {
        dest[..12].Clear();
        BinaryPrimitives.WriteUInt16BigEndian(dest, id);
        BinaryPrimitives.WriteUInt16BigEndian(dest[2..], 0x0100); // RD=1
        BinaryPrimitives.WriteUInt16BigEndian(dest[4..], 1);
        question.Wire.CopyTo(dest[12..]);
        return 12 + question.Wire.Length;
    }

    public static bool TryParseUpstream(
        ReadOnlySpan<byte> packet,
        Question expect,
        ushort expectedId,
        out ParsedUpstream? parsed,
        out bool mismatch,
        out string error)
    {
        parsed = null;
        mismatch = false;
        if (packet.Length < 12)
        {
            error = "short packet";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16BigEndian(packet) != expectedId)
        {
            error = "txid mismatch";
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((flags & 0x8000) == 0)
        {
            error = "not a response";
            return false;
        }

        if ((flags & 0x0200) != 0)
        {
            error = "truncated response";
            return false;
        }

        if (BinaryPrimitives.ReadUInt16BigEndian(packet[4..]) != 1)
        {
            error = "unexpected qdcount";
            return false;
        }

        if (!TryReadName(packet, 12, allowCompression: false, out var qendName, out var qname, out _, out error))
        {
            return false;
        }

        if (qendName + 4 > packet.Length)
        {
            error = "short question";
            return false;
        }

        var qtype = BinaryPrimitives.ReadUInt16BigEndian(packet[qendName..]);
        var qclass = BinaryPrimitives.ReadUInt16BigEndian(packet[(qendName + 2)..]);
        if (!qname.Equals(expect.Name, StringComparison.Ordinal)
            || qtype != expect.Type
            || qclass != expect.Class
            || qendName + 4 - 12 != expect.Wire.Length)
        {
            mismatch = true;
            error = "question mismatch";
            return false;
        }

        var rcode = (byte)(flags & 0x000F);
        var ancount = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]);
        var nscount = BinaryPrimitives.ReadUInt16BigEndian(packet[8..]);
        var arcount = BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        var pos = qendName + 4;

        var answers = new List<DnsRecord>(Math.Min((int)ancount, 16));
        var ttlFields = new List<TtlField>(Math.Min(ancount + nscount + arcount, 32));
        for (var i = 0; i < ancount; i++)
        {
            if (!TryParseRecord(packet, ref pos, out var record, out error))
            {
                return false;
            }

            if (record.Type != TypeOpt)
            {
                ttlFields.Add(new TtlField(record.TtlOffset, record.Ttl));
            }

            answers.Add(record);
        }

        for (var i = 0; i < nscount + arcount; i++)
        {
            if (!TryParseRecord(packet, ref pos, out var record, out _))
            {
                // Trailing sections are only used for TTL accounting; tolerate junk.
                break;
            }

            if (record.Type != TypeOpt)
            {
                ttlFields.Add(new TtlField(record.TtlOffset, record.Ttl));
            }
        }

        parsed = new ParsedUpstream
        {
            RCode = rcode,
            Answers = answers.Count == 0 ? [] : answers.ToArray(),
            TtlFields = ttlFields.Count == 0 ? [] : ttlFields.ToArray(),
        };
        error = "";
        return true;
    }

    public static bool TryBuildProbeResponse(
        Question question,
        ParsedUpstream src,
        ReadOnlySpan<byte> raw,
        int chosenIndex,
        out byte[] bytes,
        out TtlField[] ttlFields,
        out string error)
    {
        bytes = [];
        ttlFields = [];
        if ((uint)chosenIndex >= (uint)src.Answers.Length)
        {
            error = "chosen answer index out of range";
            return false;
        }

        var chosen = src.Answers[chosenIndex];
        if (chosen.Type is not (TypeA or TypeAaaa) || chosen.Class != ClassIn || chosen.Address is null)
        {
            error = "chosen answer is not A/AAAA";
            return false;
        }

        if (chosen.RDataLength is not (4 or 16)
            || chosen.RDataOffset + chosen.RDataLength > raw.Length)
        {
            error = "bad address rdata length";
            return false;
        }

        var chain = new List<DnsRecord>(4);
        var current = question.Name;
        for (var hops = 0; current != chosen.Owner; hops++)
        {
            if (hops >= MaxCnameHops)
            {
                error = "cname chain loop";
                return false;
            }

            if (!TryFindCname(src.Answers, current, out var cname))
            {
                error = "cname chain does not reach chosen record";
                return false;
            }

            chain.Add(cname);
            current = cname.CnameTarget!;
        }

        var writer = new ArrayBufferWriter<byte>(256);
        Append(writer, new byte[12]);
        Append(writer, question.Wire);
        var fields = new List<TtlField>(chain.Count + 1);
        foreach (var cname in chain)
        {
            if (cname.CnameTargetWire is null)
            {
                error = "CNAME rdata not decoded";
                return false;
            }

            AppendRecord(writer, cname, cname.CnameTargetWire, fields);
        }

        AppendRecord(writer, chosen, raw.Slice(chosen.RDataOffset, chosen.RDataLength), fields);

        bytes = writer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes, question.Id);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), ResponseFlags(question, RCodeNoError));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), (ushort)(chain.Count + 1));
        ttlFields = fields.ToArray();
        error = "";
        return true;
    }

    public static int BuildServfail(Span<byte> dest, Question question)
    {
        dest[..12].Clear();
        BinaryPrimitives.WriteUInt16BigEndian(dest, question.Id);
        BinaryPrimitives.WriteUInt16BigEndian(dest[2..], ResponseFlags(question, RCodeServFail));
        BinaryPrimitives.WriteUInt16BigEndian(dest[4..], 1);
        question.Wire.CopyTo(dest[12..]);
        return 12 + question.Wire.Length;
    }

    public static ushort ResponseFlags(Question question, int rcode)
        => (ushort)(0x8080
            | (rcode & 0x000F)
            | (question.Rd ? 0x0100 : 0)
            | (question.Cd ? 0x0010 : 0));

    public static uint EffectiveTtl(uint ttl)
        => ttl == 0 ? DefaultTtl : ttl;

    public static uint ResponseTtl(Question question, ParsedUpstream parsed)
    {
        foreach (var answer in parsed.Answers)
        {
            if (answer.Type == question.Type && answer.Class == ClassIn)
            {
                return EffectiveTtl(answer.Ttl);
            }
        }

        return DefaultTtl;
    }

    public static string QTypeName(ushort qtype) => qtype switch
    {
        1 => "A",
        2 => "NS",
        5 => "CNAME",
        6 => "SOA",
        12 => "PTR",
        15 => "MX",
        16 => "TXT",
        28 => "AAAA",
        33 => "SRV",
        64 => "SVCB",
        65 => "HTTPS",
        _ => "TYPE" + qtype.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    internal static bool TryFindCname(DnsRecord[] answers, string owner, out DnsRecord found)
    {
        foreach (ref readonly var record in answers.AsSpan())
        {
            if (record.Type == TypeCname
                && record.Class == ClassIn
                && record.CnameTarget is not null
                && record.Owner.Equals(owner, StringComparison.Ordinal))
            {
                found = record;
                return true;
            }
        }

        found = default;
        return false;
    }

    private static void AppendRecord(ArrayBufferWriter<byte> writer, DnsRecord record, ReadOnlySpan<byte> rdata, List<TtlField> ttlFields)
    {
        Append(writer, record.OwnerWire);
        AppendU16(writer, record.Type);
        AppendU16(writer, record.Class);
        var ttlOffset = writer.WrittenCount;
        AppendU32(writer, record.Ttl);
        ttlFields.Add(new TtlField(ttlOffset, record.Ttl));
        AppendU16(writer, (ushort)rdata.Length);
        Append(writer, rdata);
    }

    private static void Append(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> data)
    {
        var span = writer.GetSpan(data.Length);
        data.CopyTo(span);
        writer.Advance(data.Length);
    }

    private static void AppendU16(ArrayBufferWriter<byte> writer, ushort value)
    {
        var span = writer.GetSpan(2);
        BinaryPrimitives.WriteUInt16BigEndian(span, value);
        writer.Advance(2);
    }

    private static void AppendU32(ArrayBufferWriter<byte> writer, uint value)
    {
        var span = writer.GetSpan(4);
        BinaryPrimitives.WriteUInt32BigEndian(span, value);
        writer.Advance(4);
    }

    private static bool TryParseRecord(
        ReadOnlySpan<byte> packet,
        ref int pos,
        out DnsRecord record,
        out string error)
    {
        record = default;
        if (!TryReadName(packet, pos, allowCompression: true, out var afterName, out var owner, out var ownerWire, out error))
        {
            return false;
        }

        if (afterName + 10 > packet.Length)
        {
            error = "short rr";
            return false;
        }

        var type = BinaryPrimitives.ReadUInt16BigEndian(packet[afterName..]);
        var cls = BinaryPrimitives.ReadUInt16BigEndian(packet[(afterName + 2)..]);
        var ttlOffset = afterName + 4;
        var ttl = BinaryPrimitives.ReadUInt32BigEndian(packet[ttlOffset..]);
        var rdlen = BinaryPrimitives.ReadUInt16BigEndian(packet[(afterName + 8)..]);
        var rdataOffset = afterName + 10;
        var end = rdataOffset + rdlen;
        if (end > packet.Length)
        {
            error = "rdata out of bounds";
            return false;
        }

        string? cnameTarget = null;
        byte[]? cnameTargetWire = null;
        IPAddress? address = null;
        switch (type)
        {
            case TypeCname:
                if (!TryReadName(packet, rdataOffset, allowCompression: true, out var afterCname, out cnameTarget, out cnameTargetWire, out error))
                {
                    error = "bad cname rdata";
                    return false;
                }

                if (afterCname != end)
                {
                    error = "bad cname rdata";
                    return false;
                }
                break;
            case TypeA:
                if (rdlen != 4)
                {
                    error = "bad address rdata length";
                    return false;
                }

                address = new IPAddress(packet.Slice(rdataOffset, 4));
                break;
            case TypeAaaa:
                if (rdlen != 16)
                {
                    error = "bad address rdata length";
                    return false;
                }

                address = new IPAddress(packet.Slice(rdataOffset, 16));
                break;
        }

        record = new DnsRecord
        {
            Owner = owner,
            OwnerWire = ownerWire,
            Type = type,
            Class = cls,
            Ttl = ttl,
            TtlOffset = ttlOffset,
            RDataOffset = rdataOffset,
            RDataLength = rdlen,
            CnameTarget = cnameTarget,
            CnameTargetWire = cnameTargetWire,
            Address = address,
        };
        pos = end;
        error = "";
        return true;
    }

    private static bool ValidateQName(ReadOnlySpan<byte> wire, out string error)
    {
        var pos = 0;
        while (wire[pos] != 0)
        {
            var len = wire[pos++];
            for (var i = 0; i < len; i++)
            {
                if (wire[pos++] == (byte)'.')
                {
                    error = "dot in qname label";
                    return false;
                }
            }
        }

        error = "";
        return true;
    }

    private static bool TryReadName(
        ReadOnlySpan<byte> packet,
        int start,
        bool allowCompression,
        out int next,
        out string lowerName,
        out byte[] wire,
        out string error)
    {
        next = 0;
        lowerName = "";
        wire = [];
        Span<byte> wireBuf = stackalloc byte[255];
        Span<char> charBuf = stackalloc char[255];
        var wireLen = 0;
        var charLen = 0;
        var pos = start;
        var nextPos = -1;
        var jumps = 0;

        while (true)
        {
            if ((uint)pos >= (uint)packet.Length)
            {
                error = "name out of bounds";
                return false;
            }

            var len = packet[pos];
            if (len == 0)
            {
                if (wireLen + 1 > 255)
                {
                    error = "name too long";
                    return false;
                }

                wireBuf[wireLen++] = 0;
                if (nextPos < 0)
                {
                    nextPos = pos + 1;
                }

                next = nextPos;
                wire = wireBuf[..wireLen].ToArray();
                lowerName = new string(charBuf[..charLen]);
                error = "";
                return true;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (!allowCompression)
                {
                    error = "compressed question name";
                    return false;
                }

                if (pos + 1 >= packet.Length)
                {
                    error = "truncated pointer";
                    return false;
                }

                if (nextPos < 0)
                {
                    nextPos = pos + 2;
                }

                var pointer = ((len & 0x3F) << 8) | packet[pos + 1];
                if (++jumps > 64 || pointer >= packet.Length)
                {
                    error = "bad compression pointer";
                    return false;
                }

                pos = pointer;
                continue;
            }

            if ((len & 0xC0) != 0)
            {
                error = "bad label type";
                return false;
            }

            var labelLength = (int)len;
            if (pos + 1 + labelLength > packet.Length)
            {
                error = "label out of bounds";
                return false;
            }

            // Leave one byte for the trailing root label.
            if (wireLen + 1 + labelLength + 1 > 255)
            {
                error = "name too long";
                return false;
            }

            if (charLen + (charLen > 0 ? 1 : 0) + labelLength > charBuf.Length)
            {
                error = "name too long";
                return false;
            }

            if (charLen > 0)
            {
                charBuf[charLen++] = '.';
            }

            wireBuf[wireLen++] = len;
            var label = packet.Slice(pos + 1, labelLength);
            label.CopyTo(wireBuf[wireLen..]);
            wireLen += labelLength;
            foreach (var b in label)
            {
                charBuf[charLen++] = b is >= (byte)'A' and <= (byte)'Z'
                    ? (char)(b + 32)
                    : (char)b;
            }

            pos += 1 + labelLength;
        }
    }
}
