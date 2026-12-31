using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public static class DarkwoodSaveBundle
{
    private const int Magic=0x44534650,Schema=3,MaxFiles=24; private const long MaxBytes=128L*1024*1024;
    private static readonly string[] Files={"sav.dat","sav.dat_bak","savs.dat","savs.dat_bak","savch.dat","savch.dat_bak"};
    /// <summary>Remove the A* graph from guest save transfers.
    /// Guests do not need local pathfinding for frozen AI proxies.</summary>
    public static byte[] BuildForClient(string baseDirectory,int profileId)=>BuildInternal(baseDirectory,profileId,StripGraphs);
    public static byte[] Build(string baseDirectory,int profileId)=>BuildInternal(baseDirectory,profileId,null);
    private static byte[] BuildInternal(string baseDirectory,int profileId,System.Func<string,byte[],byte[]>? transform)
    {
        ValidateProfile(profileId);var list=new List<KeyValuePair<string,byte[]>>();Add(list,baseDirectory,"profs.dat",true,transform);Add(list,baseDirectory,"profs.dat_bak",false,transform);Add(list,baseDirectory,"playerState.dat",false,transform);var profile=Path.Combine(baseDirectory,"prof"+profileId);foreach(var f in Files)Add(list,profile,Path.Combine("prof"+profileId,f),false,transform,f);
        if(!list.Any(x=>x.Key.EndsWith("sav.dat",StringComparison.OrdinalIgnoreCase))||!list.Any(x=>x.Key.EndsWith("savs.dat",StringComparison.OrdinalIgnoreCase)))throw new FileNotFoundException("Active profile save files are missing.");
        using var output=new MemoryStream();using(var gzip=new GZipStream(output,CompressionLevel.Optimal,true))using(var writer=new BinaryWriter(gzip,Encoding.UTF8,true)){writer.Write(Magic);writer.Write(Schema);writer.Write(profileId);writer.Write(list.Count);foreach(var file in list){writer.Write(file.Key.Replace('\\','/'));writer.Write(file.Value.Length);writer.Write(file.Value);}}return output.ToArray();
    }
    // Only the network copy may be changed. A -1 location ID is a placeholder,
    // not a loaded room. Let vanilla rebuild it before the registry scan.
    private static byte[] RestoreGuestRoom(byte[] data, string room)
    {
        if (room != "dream_tutorial_00" && room != "dream_tutorial_01") return data;
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(Encoding.UTF8.GetString(data).TrimStart('\uFEFF')));
        reader.DateParseHandling = Newtonsoft.Json.DateParseHandling.None;
        var save = Newtonsoft.Json.Linq.JObject.Load(reader);
        var dream = save["drS"];
        var outside = save["outS"];
        if (dream == null || outside == null || (bool?)dream["wantToDream"] != false ||
            (string?)outside["currentLocationName"] != room ||
            !(outside["spawnedLocationsKeys"] is Newtonsoft.Json.Linq.JArray keys) ||
            !(outside["spawnedLocationsValuesIDs"] is Newtonsoft.Json.Linq.JArray ids) ||
            keys.Count != ids.Count || (int?)outside["actualSpawnedLocationsCount"] != keys.Count) return data;
        var index = keys.ToList().FindIndex(k => (string?)k == room);
        if (index < 0 || (int?)ids[index] != -1) return data;
        keys.RemoveAt(index);
        ids.RemoveAt(index);
        outside["actualSpawnedLocationsCount"] = keys.Count;
        outside["currentLocationName"] = "";
        dream["wantToDream"] = true;
        dream["dreamName"] = room;
        UnityEngine.Debug.Log("[JOIN] Restoring guest room " + room);
        return Encoding.UTF8.GetBytes(save.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static byte[] StripGraphs(string relative,byte[] data)
    {
        var normalized=relative.Replace('/','\\');
        var name=Path.GetFileName(normalized);
        if (name.Equals("sav.dat", StringComparison.OrdinalIgnoreCase))
        {
            var dreams = Singleton<Dreams>.Instance;
            if (dreams != null && dreams.dreaming && dreams.preset != null &&
                !dreams.switchingDream && !dreams.wantToDream)
                return RestoreGuestRoom(data, dreams.preset.name);
        }
        if(!name.Equals("savs.dat",StringComparison.OrdinalIgnoreCase)&&!name.Equals("savs.dat_bak",StringComparison.OrdinalIgnoreCase))return data;
        var text=Encoding.UTF8.GetString(data);
        // Send the original data when the graph field is missing or ambiguous.
        var stripped=DarkwoodMultiplayerFramework.Core.DarkwoodSaveStrip.TryStrip(text);
        if(stripped==null)return data;
        try
        {
            // Validate the resulting JSON before sending.
            var parsed=Newtonsoft.Json.Linq.JObject.Parse(stripped);
            if(parsed["graph"]==null)throw new System.IO.InvalidDataException("graph field missing after strip.");
            UnityEngine.Debug.Log("Stripped the navigation graph from the guest save ("+text.Length+" → "+stripped.Length+" characters, about -"+100L*(text.Length-stripped.Length)/Math.Max(1,text.Length)+"%).");
            return Encoding.UTF8.GetBytes(stripped);
        }
        catch
        {
            UnityEngine.Debug.LogWarning("Graph removal produced invalid JSON. Sending the unmodified save.");
            return data;
        }
    }
    public static int Extract(byte[] bundle,string destination)
    {
        Directory.CreateDirectory(destination);using var input=new MemoryStream(bundle,false);using var gzip=new GZipStream(input,CompressionMode.Decompress);using var reader=new BinaryReader(gzip,Encoding.UTF8);if(reader.ReadInt32()!=Magic||reader.ReadInt32()!=Schema)throw new InvalidDataException("Save bundle header mismatch.");var profile=reader.ReadInt32();var count=reader.ReadInt32();ValidateProfile(profile);if(count<=0||count>MaxFiles)throw new InvalidDataException("Save bundle file count is invalid.");var root=Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;long total=0;for(var i=0;i<count;i++){var relative=reader.ReadString().Replace('/',Path.DirectorySeparatorChar);if(!Allowed(relative,profile))throw new InvalidDataException("Rejected save path: "+relative);var length=reader.ReadInt32();total+=length;if(length<0||total>MaxBytes)throw new InvalidDataException("Extracted save size is invalid.");var data=reader.ReadBytes(length);if(data.Length!=length)throw new EndOfStreamException(relative);var path=Path.GetFullPath(Path.Combine(root,relative));if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Save path escaped destination.");var parent=Path.GetDirectoryName(path);if(parent==null)throw new InvalidDataException("Save path has no parent.");Directory.CreateDirectory(parent);File.WriteAllBytes(path,data);}return profile;
    }
    private static void Add(List<KeyValuePair<string,byte[]>> list,string directory,string relative,bool required,System.Func<string,byte[],byte[]>? transform,string? fileName=null){var path=Path.Combine(directory,fileName??relative);if(!File.Exists(path)){if(required)throw new FileNotFoundException("Required save file missing.",path);return;}using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);if(stream.Length<0||stream.Length>MaxBytes)throw new InvalidDataException("Save file too large.");var data=new byte[stream.Length];var offset=0;while(offset<data.Length){var read=stream.Read(data,offset,data.Length-offset);if(read<=0)throw new EndOfStreamException(path);offset+=read;}if(transform!=null)data=transform(relative,data);list.Add(new KeyValuePair<string,byte[]>(relative,data));}
    private static bool Allowed(string path,int profile){if(path.Equals("profs.dat",StringComparison.OrdinalIgnoreCase)||path.Equals("profs.dat_bak",StringComparison.OrdinalIgnoreCase)||path.Equals("playerState.dat",StringComparison.OrdinalIgnoreCase))return true;var prefix="prof"+profile+Path.DirectorySeparatorChar;if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return false;var name=path.Substring(prefix.Length);return Files.Any(x=>x.Equals(name,StringComparison.OrdinalIgnoreCase));}
    private static void ValidateProfile(int id){if(id<1||id>5)throw new InvalidDataException("Invalid profile id.");}
}
