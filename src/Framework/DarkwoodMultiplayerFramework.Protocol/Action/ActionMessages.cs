using System;
using System.IO;
using System.Text;

namespace DarkwoodMultiplayerFramework.Protocol;

public enum ActionKindWire : byte
{
    Pickup = 1,
    ContainerTake = 2,
    ContainerPut = 3,
    Attack = 4,
    DoorInteract = 5,
    WindowInteract = 6,
    ItemActivate = 7,
    DropItem = 8,
    ItemInteract = 9,
    ContainerMove = 10,
    DeployItem = 11,
    ContainerGrab = 12,       // Move a shared stack to the cursor.
    HeldToInventory = 13,     // Return the held item to the player's inventory.
    PlayerGrab = 14,          // Take an item from the backpack or hotbar.
    HeldToContainer = 15,     // Place, stack or swap the held item in a shared container.
    StateObjectInteract = 16, // Request a host interaction with a world object.
    PlayerAction = 17,       // Relay an action already performed locally.
    PadlockUnlock = 18       // Host verifies a submitted combination before unlocking.
}

/// <summary>Identifies the authoritative source to debit for a drop.</summary>
public enum DropOriginWire : byte
{
    /// <summary>A slot in the player's backpack or hotbar.</summary>
    PlayerSlot = 0,
    /// <summary>A slot belonging to a shared container, corpse or trader.</summary>
    SharedContainer = 1,
    /// <summary>The item held on the player's cursor.</summary>
    HeldItem = 2
}

/// <summary>Host cursor state used to restore the local cursor.</summary>
public readonly struct HeldItemStatePayload
{
    public HeldItemStatePayload(string type,int amount,float durability,int quality,bool recipe,int ammo=0)
        : this(type,amount,durability,quality,recipe,new EquipmentState(ammo)) { }
    public HeldItemStatePayload(string type,int amount,float durability,int quality,bool recipe, EquipmentState equipment)
    {Type=type;Amount=amount;Durability=durability;Quality=quality;Recipe=recipe;Equipment=equipment;}
    public EquipmentState Equipment { get; }
    public string Type { get; } public int Amount { get; } public float Durability { get; } public int Quality { get; } public bool Recipe { get; } public int Ammo => Equipment.Ammo;
    public bool IsEmpty => string.IsNullOrEmpty(Type) || Amount <= 0;
}

public readonly struct ContainerGrabPayload
{
    public ContainerGrabPayload(int slotIndex,int amount){SlotIndex=slotIndex;Amount=amount;}
    public int SlotIndex { get; } public int Amount { get; }
}

/// <summary>Place a held item into the specified inventory slot.</summary>
public readonly struct HeldToInventoryPayload
{
    public HeldToInventoryPayload(bool fromHotbar,int targetSlot){FromHotbar=fromHotbar;TargetSlot=targetSlot;}
    public bool FromHotbar { get; } public int TargetSlot { get; }
}

/// <summary>Grab from a backpack or hotbar slot.</summary>
public readonly struct PlayerGrabPayload
{
    public PlayerGrabPayload(bool fromHotbar,int slotIndex){FromHotbar=fromHotbar;SlotIndex=slotIndex;}
    public bool FromHotbar { get; } public int SlotIndex { get; }
}

/// <summary>Place a held item in a specific shared-container slot.</summary>
public readonly struct HeldToContainerPayload
{
    public HeldToContainerPayload(int slotIndex){SlotIndex=slotIndex;}
    public int SlotIndex { get; }
}

/// <summary>Request a world interaction for the host to execute.</summary>
public readonly struct StateObjectIntentPayload
{
    public StateObjectIntentPayload(string interaction){Interaction=interaction??string.Empty;}
    public string Interaction { get; }
}

/// <summary>Relay a completed action such as vaulting or starting an animation.</summary>
public readonly struct PlayerActionPayload
{
    public PlayerActionPayload(string action){Action=action??string.Empty;}
    public string Action { get; }
}

/// <summary>Request a drop by slot and location. The host supplies the item properties.</summary>
public readonly struct DropItemPayload
{
    public DropItemPayload(bool fromHotbar,int slotIndex,int amount,float x,float y,float z,float qx,float qy,float qz,float qw,
        DropOriginWire origin = DropOriginWire.PlayerSlot, ulong containerValue = 0, bool containerPersistent = false)
    {FromHotbar=fromHotbar;SlotIndex=slotIndex;Amount=amount;X=x;Y=y;Z=z;Qx=qx;Qy=qy;Qz=qz;Qw=qw;Origin=origin;ContainerValue=containerValue;ContainerPersistent=containerPersistent;}
    public bool FromHotbar { get; }
    public int SlotIndex { get; }
    public int Amount { get; }
    public float X { get; } public float Y { get; } public float Z { get; }
    public float Qx { get; } public float Qy { get; } public float Qz { get; } public float Qw { get; }
    public DropOriginWire Origin { get; }
    /// <summary>Host-assigned ID of the source container.</summary>
    public ulong ContainerValue { get; }
    public bool ContainerPersistent { get; }
}

public readonly struct ActionRequestMessage
{
    public ActionRequestMessage(Guid requestId,int playerId,ActionKindWire kind,ulong targetValue,bool targetPersistent,ulong expectedRevision,byte[] payload)
    {RequestId=requestId;PlayerId=playerId;Kind=kind;TargetValue=targetValue;TargetPersistent=targetPersistent;ExpectedRevision=expectedRevision;Payload=payload??Array.Empty<byte>();}
    public Guid RequestId{get;} public int PlayerId{get;} public ActionKindWire Kind{get;} public ulong TargetValue{get;} public bool TargetPersistent{get;} public ulong ExpectedRevision{get;} public byte[] Payload{get;}
}

public readonly struct ActionResultMessage
{
    public ActionResultMessage(Guid requestId,ActionKindWire kind,ulong targetValue,bool targetPersistent,ulong revision,byte[] payload)
    {RequestId=requestId;Kind=kind;TargetValue=targetValue;TargetPersistent=targetPersistent;Revision=revision;Payload=payload??Array.Empty<byte>();}
    public Guid RequestId{get;} public ActionKindWire Kind{get;} public ulong TargetValue{get;} public bool TargetPersistent{get;} public ulong Revision{get;} public byte[] Payload{get;}
}

public readonly struct ActionRejectedMessage
{
    public ActionRejectedMessage(Guid requestId,ActionKindWire kind,ulong targetValue,bool targetPersistent,ulong currentRevision,string errorCode)
    {RequestId=requestId;Kind=kind;TargetValue=targetValue;TargetPersistent=targetPersistent;CurrentRevision=currentRevision;ErrorCode=errorCode??string.Empty;}
    public Guid RequestId{get;} public ActionKindWire Kind{get;} public ulong TargetValue{get;} public bool TargetPersistent{get;} public ulong CurrentRevision{get;} public string ErrorCode{get;}
}

/// <summary>Pick up a world drop directly into inventory.</summary>
public readonly struct PickupPayload
{
    public PickupPayload(string itemType,int amount){ItemType=itemType??string.Empty;Amount=amount;}
    public string ItemType {get;} public int Amount {get;}
}

/// <summary>Legacy request to pick up a world drop onto the cursor.</summary>
public readonly struct PickupResultPayload
{
    public PickupResultPayload(string itemType,int amount,float durability,int quality,bool recipe)
    {ItemType=itemType??string.Empty;Amount=amount;Durability=durability;Quality=quality;Recipe=recipe;}
    public string ItemType{get;} public int Amount{get;} public float Durability{get;} public int Quality{get;} public bool Recipe{get;}
}

public readonly struct ContainerTakePayload
{
    public ContainerTakePayload(int slotIndex, int amount)
    { SlotIndex=slotIndex; Amount=amount; }
    public int SlotIndex {get;}
    /// <summary>Requested amount. A negative value means the complete stack.</summary>
    public int Amount {get;}
}

public readonly struct ContainerPutPayload
{
    public ContainerPutPayload(bool hotbar, int slotIndex, int amount) : this(hotbar,slotIndex,-1,amount){}
    public ContainerPutPayload(bool hotbar, int slotIndex, int destinationSlotIndex, int amount)
    { Hotbar=hotbar; SlotIndex=slotIndex; DestinationSlotIndex=destinationSlotIndex; Amount=amount; }
    public bool Hotbar {get;}
    public int SlotIndex {get;}
    /// <summary>Exact destination slot for drag/drop. A negative value means quick-transfer to any suitable slot.</summary>
    public int DestinationSlotIndex {get;}
    /// <summary>Requested amount. A negative value means the complete stack.</summary>
    public int Amount {get;}
}

/// <summary>The complete host-owned inventory state for the requesting player.</summary>
public readonly struct PlayerInventoryStatePayload
{
    public PlayerInventoryStatePayload(InventorySlotWire[] backpack, InventorySlotWire[] hotbar)
        : this(backpack, hotbar, 0, 0) { }
    public PlayerInventoryStatePayload(InventorySlotWire[] backpack, InventorySlotWire[] hotbar, int revision, int playerId)
    { Backpack=backpack??Array.Empty<InventorySlotWire>(); Hotbar=hotbar??Array.Empty<InventorySlotWire>(); Revision=revision; PlayerId=playerId; }
    public InventorySlotWire[] Backpack {get;}
    public InventorySlotWire[] Hotbar {get;}
    /// <summary>Inventory revision incremented on each authoritative update.</summary>
    public int Revision {get;}
    public int PlayerId {get;}
}

/// <summary>Player inventory commit with a client revision.</summary>
public readonly struct InventoryCommitMessage
{
    public InventoryCommitMessage(int playerId, int revision, InventorySlotWire[] backpack, InventorySlotWire[] hotbar)
    { PlayerId=playerId; Revision=revision; Backpack=backpack??Array.Empty<InventorySlotWire>(); Hotbar=hotbar??Array.Empty<InventorySlotWire>(); }
    public int PlayerId {get;} public int Revision {get;} public InventorySlotWire[] Backpack {get;} public InventorySlotWire[] Hotbar {get;}
}

/// <summary>Container commit checked against its base revision.</summary>
public readonly struct ContainerCommitMessage
{
    public ContainerCommitMessage(Guid transactionId, ulong containerValue, bool containerPersistent, int baseContainerRevision, InventorySlotWire[] containerSlots, int playerId, int playerInventoryRevision, InventorySlotWire[] backpackAfter, InventorySlotWire[] hotbarAfter)
    { TransactionId=transactionId; ContainerValue=containerValue; ContainerPersistent=containerPersistent; BaseContainerRevision=baseContainerRevision; ContainerSlots=containerSlots??Array.Empty<InventorySlotWire>(); PlayerId=playerId; PlayerInventoryRevision=playerInventoryRevision; BackpackAfter=backpackAfter??Array.Empty<InventorySlotWire>(); HotbarAfter=hotbarAfter??Array.Empty<InventorySlotWire>(); }
    public Guid TransactionId {get;} public ulong ContainerValue {get;} public bool ContainerPersistent {get;} public int BaseContainerRevision {get;} public InventorySlotWire[] ContainerSlots {get;} public int PlayerId {get;} public int PlayerInventoryRevision {get;} public InventorySlotWire[] Backpack {get;} public InventorySlotWire[] Hotbar {get;} public InventorySlotWire[] BackpackAfter {get;} public InventorySlotWire[] HotbarAfter {get;}
}

/// <summary>Commit a drop and the inventory deduction together.</summary>
public readonly struct DropCommitMessage
{
    public DropCommitMessage(Guid transactionId, ulong localDropToken, string itemType, int amount, float durability, int quality, bool recipe, float x, float y, float z, float qx, float qy, float qz, float qw, int playerId, int playerInventoryRevision, InventorySlotWire[] backpackAfter, InventorySlotWire[] hotbarAfter, EquipmentState equipment = default)
    { Equipment=equipment; TransactionId=transactionId; LocalDropToken=localDropToken; ItemType=itemType??string.Empty; Amount=amount; Durability=durability; Quality=quality; Recipe=recipe; X=x; Y=y; Z=z; Qx=qx; Qy=qy; Qz=qz; Qw=qw; PlayerId=playerId; PlayerInventoryRevision=playerInventoryRevision; BackpackAfter=backpackAfter??Array.Empty<InventorySlotWire>(); HotbarAfter=hotbarAfter??Array.Empty<InventorySlotWire>(); }
    public EquipmentState Equipment { get; }
    public Guid TransactionId {get;} public ulong LocalDropToken {get;} public string ItemType {get;} public int Amount {get;} public float Durability {get;} public int Quality {get;} public bool Recipe {get;} public float X {get;} public float Y {get;} public float Z {get;} public float Qx {get;} public float Qy {get;} public float Qz {get;} public float Qw {get;} public int PlayerId {get;} public int PlayerInventoryRevision {get;} public InventorySlotWire[] BackpackAfter {get;} public InventorySlotWire[] HotbarAfter {get;}
}

/// <summary>Commit a pickup and the inventory change together.</summary>
public readonly struct PickupCommitMessage
{
    public PickupCommitMessage(Guid transactionId, ulong runtimeEntityId, bool persistent, string itemType, int amount, int playerId, int playerInventoryRevision, InventorySlotWire[] backpackAfter, InventorySlotWire[] hotbarAfter)
    { TransactionId=transactionId; RuntimeEntityId=runtimeEntityId; Persistent=persistent; ItemType=itemType??string.Empty; Amount=amount; PlayerId=playerId; PlayerInventoryRevision=playerInventoryRevision; BackpackAfter=backpackAfter??Array.Empty<InventorySlotWire>(); HotbarAfter=hotbarAfter??Array.Empty<InventorySlotWire>(); }
    public Guid TransactionId {get;} public ulong RuntimeEntityId {get;} public bool Persistent {get;} public string ItemType {get;} public int Amount {get;} public int PlayerId {get;} public int PlayerInventoryRevision {get;} public InventorySlotWire[] BackpackAfter {get;} public InventorySlotWire[] HotbarAfter {get;}
}

/// <summary>Host reply to the client that initiated a drop.</summary>
public readonly struct DropCommitAckMessage
{
    public DropCommitAckMessage(ulong localDropToken, ulong runtimeEntityId, bool persistent)
    { LocalDropToken=localDropToken; RuntimeEntityId=runtimeEntityId; Persistent=persistent; }
    public ulong LocalDropToken {get;} public ulong RuntimeEntityId {get;} public bool Persistent {get;}
}

/// <summary>Confirm the new container revision to the requesting client.</summary>
public readonly struct ContainerCommitAckMessage
{
    public ContainerCommitAckMessage(Guid transactionId, ulong containerValue, bool containerPersistent, uint newRevision)
    { TransactionId=transactionId; ContainerValue=containerValue; ContainerPersistent=containerPersistent; NewRevision=newRevision; }
    public Guid TransactionId {get;} public ulong ContainerValue {get;} public bool ContainerPersistent {get;} public uint NewRevision {get;}
}

/// <summary>Restore the host's container state after a conflict.</summary>
public readonly struct ContainerReconcileMessage
{
    public ContainerReconcileMessage(Guid transactionId, ulong containerValue, bool containerPersistent, uint canonicalRevision, InventorySlotWire[] canonicalSlots)
    { TransactionId=transactionId; ContainerValue=containerValue; ContainerPersistent=containerPersistent; CanonicalRevision=canonicalRevision; CanonicalSlots=canonicalSlots??Array.Empty<InventorySlotWire>(); }
    public Guid TransactionId {get;} public ulong ContainerValue {get;} public bool ContainerPersistent {get;} public uint CanonicalRevision {get;} public InventorySlotWire[] CanonicalSlots {get;}
}

/// <summary>One container change within an atomic transaction.</summary>
public readonly struct ContainerMutation
{
    public ContainerMutation(ulong containerValue, bool containerPersistent, uint baseRevision, InventorySlotWire[] slots)
    { ContainerValue=containerValue; ContainerPersistent=containerPersistent; BaseRevision=baseRevision; Slots=slots??Array.Empty<InventorySlotWire>(); }
    public ulong ContainerValue {get;} public bool ContainerPersistent {get;} public uint BaseRevision {get;} public InventorySlotWire[] Slots {get;}
}

/// <summary>Commit a player inventory and all affected containers together.</summary>
public readonly struct InventoryTransactionCommitMessage
{
    public InventoryTransactionCommitMessage(Guid transactionId, int playerId, int playerInventoryRevision, InventorySlotWire[] backpack, InventorySlotWire[] hotbar, ContainerMutation[] containerMutations)
    { TransactionId=transactionId; PlayerId=playerId; PlayerInventoryRevision=playerInventoryRevision; Backpack=backpack??Array.Empty<InventorySlotWire>(); Hotbar=hotbar??Array.Empty<InventorySlotWire>(); ContainerMutations=containerMutations??Array.Empty<ContainerMutation>(); }
    public Guid TransactionId {get;} public int PlayerId {get;} public int PlayerInventoryRevision {get;} public InventorySlotWire[] Backpack {get;} public InventorySlotWire[] Hotbar {get;} public ContainerMutation[] ContainerMutations {get;}

    public bool CanCommit(int lastAcceptedRevision) =>
        TransactionId != Guid.Empty && PlayerInventoryRevision > lastAcceptedRevision &&
        Backpack?.Length > 0 && Hotbar?.Length > 0 && ContainerMutations?.Length > 0;
}

/// <summary>Restore the entire transaction after a conflict.</summary>
public readonly struct TransactionReconcileMessage
{
    public TransactionReconcileMessage(Guid transactionId, int playerId, int playerInventoryRevision, InventorySlotWire[] backpack, InventorySlotWire[] hotbar, ContainerReconcileMessage[] containers)
    { TransactionId=transactionId; PlayerId=playerId; PlayerInventoryRevision=playerInventoryRevision; Backpack=backpack??Array.Empty<InventorySlotWire>(); Hotbar=hotbar??Array.Empty<InventorySlotWire>(); Containers=containers??Array.Empty<ContainerReconcileMessage>(); }
    public Guid TransactionId {get;} public int PlayerId {get;} public int PlayerInventoryRevision {get;} public InventorySlotWire[] Backpack {get;} public InventorySlotWire[] Hotbar {get;} public ContainerReconcileMessage[] Containers {get;}
}

/// <summary>Test messages exchanged between host and client.
/// Coordinate test phases and assertions without carrying game state.
/// Normal clients do not register this handler.</summary>
public readonly struct TestControlMessage
{
    public TestControlMessage(string kind, string scenario, int phase, string payloadJson)
    { Kind=kind??string.Empty; Scenario=scenario??string.Empty; Phase=phase; PayloadJson=payloadJson??string.Empty; }
    public string Kind {get;}        // "Ready" | "Start" | "PhaseComplete" | "Check" | "Complete" | "Abort"
    public string Scenario {get;}    // Scenario name.
    public int Phase {get;}          // Phase number.
    public string PayloadJson {get;} // Assertion or context as JSON.
}

/// <summary>Host-authoritative guest bootstrap: the spawn position and inventory a joining client applies right before Ready.</summary>

public readonly struct AttackPayload
{
    public AttackPayload(byte attackKind, bool fromHotbar, int slotIndex, float dirX, float dirZ, float posX, float posZ)
    { AttackKind=attackKind; FromHotbar=fromHotbar; SlotIndex=slotIndex; DirX=dirX; DirZ=dirZ; PosX=posX; PosZ=posZ; }
    /// <summary>1 = melee, 2 = special melee.</summary>
    public byte AttackKind {get;}
    public bool FromHotbar {get;}
    public int SlotIndex {get;}
    /// <summary>Horizontal aim direction (Darkwood uses transform.up as the attack vector; x/z only).</summary>
    public float DirX {get;} public float DirZ {get;}
    /// <summary>Client player position at swing time; the host sanity-checks it against the tracked remote pose.</summary>
    public float PosX {get;} public float PosZ {get;}
}

/// <summary>Runtime entity category. Adding a kind requires a protocol version bump.</summary>

public readonly struct InteractPayload
{
    public InteractPayload(int valueA) { ValueA = valueA; }
    /// <summary>For WindowInteract: the requested destination barricade health passed to Window.barricade.</summary>
    public int ValueA {get;}
}

/// <summary>Single source of truth for the wire identity.</summary>
/// <remarks>
/// The framework does NOT support backward compatibility: FrameworkVersion is the
/// single version gate (PROTO-001 resolution). The internal SaveBundle wire (3) and
/// WorldSnapshotWire schema (2) headers are implementation details implied by the
/// framework version and are not negotiated separately.
/// </remarks>
