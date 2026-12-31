#nullable disable
using System.IO;
namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        internal static void Install() { InstallCore(); InstallSurvival(); InstallBooks(); InstallGrowth(); InstallJointDreams(); InstallSound(); InstallChapters(); InstallEnding(); InstallFinale(); InstallLanguage(); InstallAggro(); InstallTrade(); InstallSaws(); InstallTraps(); InstallStructures(); InstallLobby(); InstallStory(); InstallSpawns(); }
        internal static void Frame() { NetworkFrame(); SurvivalFrame(); EnemySettingsFrame(); BookFrame(); CaptureCharacter(false); GatheringFrame(); RadioContacts(); SoundFrame(); RoadFrame(); FinalFrame(); LobbyFrame(); StoryFrame(); PollCheckpoint(); SeatFrame(); TradeFrame(); SawFrame(); TrapFrame(); }
        internal static void Draw() { RefreshChapterVisibility(); UpdateDisplay(); }
        static void PeerArrived(int peer) { ClearTemporaryTraderId(peer); ResetCheckpoint(); RadioJoin(peer); JoinedLobby(peer); }
        internal static bool InCombatArea(int peer) => Playing && HasReport(peer,AreaKey(),false);
        static void PeerLeft(int peer) { if(Game)Game.ForgetPush(peer); gunLimits.Remove(peer); ResetCheckpoint(); RadioLeft(peer); lastToss.Remove(peer); present.Remove(peer); ForgetCharacter(peer); ReleaseOil(peer); LeftLobby(peer); ForgetSpawn(peer); ForgetReader(peer); }
        static void OnClosed() { ReleaseLeaves(); if(Game)Game.ClearPushes(); ClearSurvival(); lastToss.Clear(); ClearGrowth(); ClearGathering(); roadGate=null; ClearFinale(); ClearSound(); ResetRadio(); CancelScan(); ClearCombat(); RestoreEnemies(); ClearTrade(); ClearOil(); ClearTraps(); ClosedLobby(); ResetCheckpoint(); ClearStory(); ClearSpawns(); }
        static void RoomPacket(int peer, Op op, BinaryReader f) { if(op==Op.Spawn || op==Op.Scene)SeatPacket(peer,op,f);else LobbyPacket(peer,op,f); }
        static void WorldPacket(int peer, Op op, BinaryReader f)
        {
            if(op==Op.Bench){WorkbenchPacket(peer,f);return;}
            if(op==Op.CaptiveSpeech){CaptivePacket(peer,f);return;}
            if(op==Op.MorningKnockout){ReceiveMorningKnockout(peer,f);return;}
            if(op==Op.MorningStatus || op==Op.HideoutExit){MorningPacket(peer,op,f);return;}
            if(op==Op.ContactSound){ReceiveContactSound(peer,f);return;}
            if(op>=Op.DownRound && op<=Op.UnarmedSwing){SurvivalPacket(peer,op,f);return;}
            if(op==Op.Checkpoint || op==Op.CheckpointHold){CheckpointPacket(peer,op,f);return;}
            if(op==Op.UnlockDoor){ReceiveDoor(peer,f);return;}
            if(op>=Op.Presence && op<=Op.GatherNotice)GatheringPacket(peer,op,f);
            if(op==Op.Growth)ReceiveGrowth(peer,f);
            if(op==Op.Throw)ReceiveToss(peer,f);
            if(op==Op.Barrier)ReceiveBarrier(peer,f);
            if(op==Op.Story || op==Op.StoryState)StoryPacket(peer,op,f);
            if(op>=Op.RoomView && op<=Op.PitHit)FinalePacket(peer,op,f);
            if((int)op>=40 && (int)op<50) SawPacket(peer,op,f);
            if((int)op>=50 && (int)op<60) TrapPacket(peer,op,f);
        }
    }
}
