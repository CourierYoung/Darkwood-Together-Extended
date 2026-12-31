#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    // Store changed slots per world and player. Unopened containers use the original contents.
    internal sealed class SupplyBook
    {
        internal const int Limit=32000, MaxData=60000;
        internal readonly Dictionary<ulong,byte[]> Rows=new Dictionary<ulong,byte[]>();
        internal readonly HashSet<ulong> Shared=new HashSet<ulong>();
        internal readonly string FileName;
        internal bool Dirty;
        const int Stamp=0x32574244;
        const long MaxFile=96L*1024*1024;
        long rowBytes;
        long Size=>16L+8L*Shared.Count+rowBytes;
        internal bool MarkShared(ulong key)
        {
            if(key==0)throw new InvalidDataException("Invalid shared drop ID");
            if(Shared.Contains(key))return false;
            if(Shared.Count>=Limit || Size+8>MaxFile)throw new InvalidDataException("Shared drop limit reached");
            Shared.Add(key);
            Dirty=true;
            return true;
        }
        internal void AddFresh(ulong key,byte[] value)
        {
            if(Rows.ContainsKey(key))throw new InvalidDataException("Duplicate supply record");
            Set(key,value);
        }
        internal SupplyBook(string path=null){ FileName=path; }
        internal static string Account(string value)
        {
            if(string.IsNullOrWhiteSpace(value))throw new InvalidDataException("Missing persistent co-op identity");
            using var sha=SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-","").Substring(0,32);
        }
        internal static byte[] Block(BinaryReader r)
        {
            int length=r.ReadInt32();
            if(length<1 || length>MaxData || length>r.BaseStream.Length-r.BaseStream.Position)
                throw new InvalidDataException("Incomplete supply slot data");
            var data=r.ReadBytes(length);
            if(data.Length!=length)throw new EndOfStreamException();
            return data;
        }
        internal bool Set(ulong key,byte[] data)
        {
            if(key==0 || data==null || data.Length<1 || data.Length>MaxData)throw new InvalidDataException("Invalid supply data length");
            if(Rows.TryGetValue(key,out var old))
            {
                if(old.SequenceEqual(data))return false;
            }
            else if(Rows.Count>=Limit)throw new InvalidDataException("Personal storage limit reached in this world");
            long difference=old==null?12L+data.Length:(long)data.Length-old.Length;
            if(Size+difference>MaxFile)throw new InvalidDataException("Supply record size limit reached");
            rowBytes+=difference;
            Rows[key]=data;
            Dirty=true;
            return true;
        }
        internal void Flush()
        {
            if(FileName==null || !Dirty)return;
            if(Size>MaxFile || Shared.Count>Limit || Rows.Count>Limit)throw new InvalidDataException("Supply file exceeds size limit");
            string temp=FileName+".new";
            CoopSavePaths.Validate(FileName);
            CoopSavePaths.Validate(temp);
            Directory.CreateDirectory(Path.GetDirectoryName(FileName));
            using(var fs=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
            using(var w=new BinaryWriter(fs))
            {
                w.Write(Stamp);
                w.Write(Shared.Count);
                foreach(var k in Shared)w.Write(k);
                w.Write(Rows.Count);
                foreach(var pair in Rows)
                {
                    w.Write(pair.Key);w.Write(pair.Value.Length);w.Write(pair.Value);
                }
                w.Write(~Stamp);
                w.Flush();fs.Flush(true);
            }
            CoopSavePaths.Commit(temp,FileName);
            Dirty=false;
        }
        internal static SupplyBook Load(string path)
        {
            CoopSavePaths.Validate(path);
            var b=new SupplyBook(path);
            if(!File.Exists(path))
            {
                if(File.Exists(path+".bak") || File.Exists(path+".new"))throw new InvalidDataException("Missing supply file. Check recovery files.");
                return b;
            }
            using var fs=File.OpenRead(path);
            using var r=new BinaryReader(fs);
            if(fs.Length>MaxFile || r.ReadInt32()!=Stamp)throw new InvalidDataException("Unsupported supply format");
            int count=r.ReadInt32();
            if(count<0 || count>Limit)throw new InvalidDataException();
            for(int i=0;i<count;i++)if(!b.MarkShared(r.ReadUInt64()))throw new InvalidDataException();
            count=r.ReadInt32();
            if(count<0 || count>Limit)throw new InvalidDataException();
            for(int i=0;i<count;i++)b.AddFresh(r.ReadUInt64(),Block(r));
            if(r.ReadInt32()!=~Stamp || fs.Position!=fs.Length)throw new InvalidDataException("Incomplete supply file");
            b.Dirty=false;
            return b;
        }
    }
}
