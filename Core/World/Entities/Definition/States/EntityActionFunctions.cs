using Helion.Audio;
using Helion.Dehacked;
using Helion.Geometry.Vectors;
using Helion.Maps.Shared;
using Helion.Maps.Specials;
using Helion.Maps.Specials.Compatibility;
using Helion.Maps.Specials.Vanilla;
using Helion.Maps.Specials.ZDoom;
using Helion.Resources.Definitions.MapInfo;
using Helion.Util;
using Helion.Util.Configs.Components;
using Helion.Util.RandomGenerators;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Physics;
using Helion.World.Sound;
using Helion.World.Special;
using NLog;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using static Helion.Dehacked.DehackedDefinition;

namespace Helion.World.Entities.Definition.States;

public static partial class EntityActionFunctions
{
    public delegate void ActionFunction(Entity entity);

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public static IReadOnlyDictionary<string, ActionFunction> AllActionFunctions => ActionFunctions;

    private static readonly ActionFunction AcsNamedExecute = static e => ZD_AcsNamedExecute(e, always: false);
    private static readonly ActionFunction AcsNamedExecuteAlways = static e => ZD_AcsNamedExecute(e, always: true);
    private static readonly ActionFunction AcsNamedExecuteWithResult = static e => ZD_AcsNamedExecute(e, always: true);

    private static readonly Dictionary<string, ActionFunction> ActionFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["__DECORATE_ANON__"] = ExecuteDecorateAnonymousBlock,
        ["ACS_EXECUTE"] = static e => ZD_AcsExecute(e, always: false),
        ["ACS_EXECUTEALWAYS"] = static e => ZD_AcsExecute(e, always: true),
        ["ACS_EXECUTEWITHRESULT"] = static e => ZD_AcsExecute(e, always: true),
        ["ACS_NAMEDEXECUTE"] = AcsNamedExecute,
        ["ACS_NAMEDEXECUTEALWAYS"] = AcsNamedExecuteAlways,
        ["ACS_NAMEDEXECUTEWITHRESULT"] = AcsNamedExecuteWithResult,
        ["ACS_NAMEDLOCKEDEXECUTE"] = static e => ZD_AcsNamedLockedExecute(e, isDoor: false),
        ["ACS_NAMEDLOCKEDEXECUTEDOOR"] = static e => ZD_AcsNamedLockedExecute(e, isDoor: true),
        ["ACS_NAMEDSUSPEND"] = ZD_AcsNamedSuspend,
        ["ACS_NAMEDTERMINATE"] = ZD_AcsNamedTerminate,
        ["RADIUS_QUAKE"] = ZD_RadiusQuake,
        ["SETPLAYERPROPERTY"] = ZD_SetPlayerProperty,
        ["THING_CHANGETID"] = ZD_ThingChangeTid,
        ["THING_DESTROY"] = ZD_ThingDestroy,
        ["THING_REMOVE"] = ZD_ThingRemove,
        ["THRUSTTHING"] = ZD_ThrustThing,
        ["THRUSTTHINGZ"] = ZD_ThrustThingZ,
        ["A_ACTIVEANDUNBLOCK"] = ZD_ActiveAndUnblock,
        ["A_ACTIVESOUND"] = ZD_ActiveSound,
        ["A_ALERTMONSTERS"] = ZD_AlertMonsters,
        ["A_BFGSOUND"] = A_BFGSound,
        ["A_BFGSPRAY"] = A_BFGSpray,
        ["A_BABYMETAL"] = A_BabyMetal,
        ["A_BARRELDESTROY"] = A_BarrelDestroy,
        ["A_BASICATTACK"] = ZD_BasicAttack,
        ["A_BETASKULLATTACK"] = ZD_BetaSkullAttack,
        ["A_BISHOPMISSILEWEAVE"] = ZD_BishopMissileWeave,
        ["A_BLAST"] = ZD_Blast,
        ["A_BOSSDEATH"] = A_BossDeath,
        ["A_BRAINAWAKE"] = A_BrainAwake,
        ["A_BRAINDIE"] = A_BrainDie,
        ["A_BRAINEXPLODE"] = A_BrainExplode,
        ["A_BRAINPAIN"] = A_BrainPain,
        ["A_BRAINSCREAM"] = A_BrainScream,
        ["A_BRAINSPIT"] = A_BrainSpit,
        ["A_BRUISATTACK"] = A_BruisAttack,
        ["A_BSPIATTACK"] = A_BspiAttack,
        ["A_BULLETATTACK"] = ZD_CustomBulletAttack,
        ["A_BURST"] = ZD_Burst,
        ["A_CPOSATTACK"] = A_CPosAttack,
        ["A_CPOSREFIRE"] = A_CPosRefire,
        ["A_CSTAFFMISSILESLITHER"] = ZD_CStaffMissileSlither,
        ["A_CENTAURDEFEND"] = ZD_CentaurDefend,
        ["A_CHANGECOUNTFLAGS"] = ZD_ChangeCountFlags,
        ["A_CHANGEFLAG"] = ZD_ChangeFlag,
        ["A_CHANGEVELOCITY"] = ZD_ChangeVelocity,
        ["A_CHASE"] = A_Chase,
        ["A_CHECKBLOCK"] = ZD_CheckBlock,
        ["A_CHECKCEILING"] = ZD_CheckCeiling,
        ["A_CHECKFLAG"] = ZD_CheckFlag,
        ["A_CHECKFLOOR"] = ZD_CheckFloor,
        ["A_CHECKFORRELOAD"] = ZD_CheckForReload,
        ["A_CHECKFORRESURRECTION"] = ZD_CheckForResurrection,
        ["A_CHECKLOF"] = ZD_CheckLOF,
        ["A_CHECKPLAYERDONE"] = ZD_CheckPlayerDone,
        ["A_CHECKPROXIMITY"] = ZD_CheckProximity,
        ["A_CHECKRANGE"] = ZD_CheckRange,
        ["A_CHECKRELOAD"] = A_CheckReload,
        ["A_CHECKSIGHT"] = ZD_CheckSight,
        ["A_CHECKSIGHTORRANGE"] = ZD_CheckSightOrRange,
        ["A_CHECKSPECIES"] = ZD_CheckSpecies,
        ["A_CHECKTERRAIN"] = ZD_CheckTerrain,
        ["A_CLEARLASTHEARD"] = ZD_ClearLastHeard,
        ["A_CLEAROVERLAYS"] = ZD_ClearOverlays,
        ["A_CLEARREFIRE"] = ZD_ClearReFire,
        ["A_CLEARSHADOW"] = ZD_ClearShadow,
        ["A_CLEARSOUNDTARGET"] = ZD_ClearSoundTarget,
        ["A_CLEARTARGET"] = ZD_ClearTarget,
        ["A_CLOSESHOTGUN2"] = A_CloseShotgun2,
        ["A_COMBOATTACK"] = ZD_ComboAttack,
        ["A_COPYFRIENDLINESS"] = ZD_CopyFriendliness,
        ["A_COPYSPRITEFRAME"] = ZD_CopySpriteFrame,
        ["A_COUNTDOWN"] = ZD_Countdown,
        ["A_COUNTDOWNARG"] = ZD_CountdownArg,
        ["A_CUSTOMBULLETATTACK"] = ZD_CustomBulletAttack,
        ["A_CUSTOMCOMBOATTACK"] = ZD_CustomComboAttack,
        ["A_CUSTOMMELEEATTACK"] = ZD_CustomMeleeAttack,
        ["A_CUSTOMMISSILE"] = ZD_CustomMissile,
        ["A_CUSTOMPUNCH"] = ZD_CustomPunch,
        ["A_CUSTOMRAILGUN"] = ZD_CustomRailgun,
        ["A_CYBERATTACK"] = A_CyberAttack,
        ["A_DAMAGECHILDREN"] = ZD_DamageChildren,
        ["A_DAMAGEMASTER"] = ZD_DamageMaster,
        ["A_DAMAGESELF"] = ZD_DamageSelf,
        ["A_DAMAGESIBLINGS"] = ZD_DamageSiblings,
        ["A_DAMAGETARGET"] = ZD_DamageTarget,
        ["A_DAMAGETRACER"] = ZD_DamageTracer,
        ["A_DEQUEUECORPSE"] = ZD_DeQueueCorpse,
        ["A_DETONATE"] = A_Detonate,
        ["A_DIE"] = ZD_Die,
        ["A_DROPINVENTORY"] = ZD_DropInventory,
        ["A_DROPITEM"] = ZD_DropItem,
        ["A_DUALPAINATTACK"] = ZD_DualPainAttack,
        ["A_EXPLODE"] = A_Explode,
        ["A_EXTCHASE"] = ZD_ExtChase,
        ["A_FLOOPACTIVESOUND"] = ZD_FLoopActiveSound,
        ["A_FACEMASTER"] = ZD_FaceMaster,
        ["A_FACEMOVEMENTDIRECTION"] = ZD_FaceMovementDirection,
        ["A_FACETARGET"] = A_FaceTarget,
        ["A_FACETRACER"] = ZD_FaceTracer,
        ["A_FADEIN"] = ZD_FadeIn,
        ["A_FADEOUT"] = ZD_FadeOut,
        ["A_FADETO"] = ZD_FadeTo,
        ["A_FALL"] = A_Fall,
        ["A_FASTCHASE"] = ZD_FastChase,
        ["A_FATATTACK1"] = A_FatAttack1,
        ["A_FATATTACK2"] = A_FatAttack2,
        ["A_FATATTACK3"] = A_FatAttack3,
        ["A_FATRAISE"] = A_FatRaise,
        ["A_FIRE"] = A_Fire,
        ["A_FIREASSAULTGUN"] = ZD_FireAssaultGun,
        ["A_FIREBFG"] = A_FireBFG,
        ["A_FIREBULLETS"] = ZD_FireBullets,
        ["A_FIRECGUN"] = A_FireCGun,
        ["A_FIRECRACKLE"] = A_FireCrackle,
        ["A_FIRECUSTOMMISSILE"] = ZD_FireCustomMissile,
        ["A_FIREMISSILE"] = A_FireMissile,
        ["A_FIREOLDBFG"] = ZD_FireOldBFG,
        ["A_FIREPISTOL"] = A_FirePistol,
        ["A_FIREPLASMA"] = A_FirePlasma,
        ["A_FIREPROJECTILE"] = ZD_FireProjectile,
        ["A_FIRESTGRENADE"] = ZD_FireSTGrenade,
        ["A_FIRESHOTGUN"] = A_FireShotgun,
        ["A_FIRESHOTGUN2"] = A_FireShotgun2,
        ["A_FREEZEDEATH"] = ZD_FreezeDeath,
        ["A_FREEZEDEATHCHUNKS"] = ZD_FreezeDeathChunks,
        ["A_GENERICFREEZEDEATH"] = ZD_GenericFreezeDeath,
        ["A_GETHURT"] = ZD_GetHurt,
        ["A_GIVEINVENTORY"] = ZD_GiveInventory,
        ["A_GIVETOCHILDREN"] = ZD_GiveToChildren,
        ["A_GIVETOSIBLINGS"] = ZD_GiveToSiblings,
        ["A_GIVETOTARGET"] = ZD_GiveToTarget,
        ["A_GRAVITY"] = ZD_Gravity,
        ["A_GUNFLASH"] = A_GunFlash,
        ["A_HEADATTACK"] = A_HeadAttack,
        ["A_HIDETHING"] = ZD_HideThing,
        ["A_HOOF"] = A_Hoof,
        ["A_ICEGUYDIE"] = ZD_IceGuyDie,
        ["A_JUMP"] = ZD_Jump,
        ["A_JUMPIF"] = ZD_JumpIf,
        ["A_JUMPIFARMORTYPE"] = ZD_JumpIfArmorType,
        ["A_JUMPIFCLOSER"] = ZD_JumpIfCloser,
        ["A_JUMPIFHEALTHLOWER"] = ZD_JumpIfHealthLower,
        ["A_JUMPIFHIGHERORLOWER"] = ZD_JumpIfHigherOrLower,
        ["A_JUMPIFINTARGETINVENTORY"] = ZD_JumpIfInTargetInventory,
        ["A_JUMPIFINTARGETLOS"] = ZD_JumpIfInTargetLOS,
        ["A_JUMPIFINVENTORY"] = ZD_JumpIfInventory,
        ["A_JUMPIFMASTERCLOSER"] = ZD_JumpIfMasterCloser,
        ["A_JUMPIFNOAMMO"] = ZD_JumpIfNoAmmo,
        ["A_JUMPIFTARGETINLOS"] = ZD_JumpIfTargetInLOS,
        ["A_JUMPIFTARGETINSIDEMELEERANGE"] = ZD_JumpIfTargetInsideMeleeRange,
        ["A_JUMPIFTARGETOUTSIDEMELEERANGE"] = ZD_JumpIfTargetOutsideMeleeRange,
        ["A_JUMPIFTRACERCLOSER"] = ZD_JumpIfTracerCloser,
        ["A_KEENDIE"] = A_KeenDie,
        ["A_KILLCHILDREN"] = ZD_KillChildren,
        ["A_KILLMASTER"] = ZD_KillMaster,
        ["A_KILLSIBLINGS"] = ZD_KillSiblings,
        ["A_KILLTARGET"] = ZD_KillTarget,
        ["A_KILLTRACER"] = ZD_KillTracer,
        ["A_KLAXONBLARE"] = ZD_KlaxonBlare,
        ["A_LIGHT"] = ZD_Light,
        ["A_LIGHT0"] = A_Light0,
        ["A_LIGHT1"] = A_Light1,
        ["A_LIGHT2"] = A_Light2,
        ["A_LIGHTINVERSE"] = ZD_LightInverse,
        ["A_LINEATTACK"] = ZD_LineAttack,
        ["A_LOADSHOTGUN2"] = A_LoadShotgun2,
        ["A_LOG"] = ZD_Log,
        ["A_LOGFLOAT"] = ZD_LogFloat,
        ["A_LOGINT"] = ZD_LogInt,
        ["A_LOOK"] = A_Look,
        ["A_LOOK2"] = ZD_Look2,
        ["A_LOOKEX"] = ZD_LookEx,
        ["A_LOOPACTIVESOUND"] = ZD_LoopActiveSound,
        ["A_LOWGRAVITY"] = ZD_LowGravity,
        ["A_LOWER"] = A_Lower,
        ["A_M_SAW"] = ZD_M_Saw,
        ["A_MELEEATTACK"] = ZD_MeleeAttack,
        ["A_METAL"] = A_Metal,
        ["A_MISSILEATTACK"] = ZD_MissileAttack,
        ["A_MONSTERRAIL"] = ZD_CustomRailgun,
        ["A_MONSTERREFIRE"] = ZD_MonsterRefire,
        ["A_MORPH"] = ZD_Morph,
        ["A_MUSHROOM"] = A_Mushroom,
        ["A_NOBLOCKING"] = A_NoBlocking,
        ["A_NOGRAVITY"] = ZD_NoGravity,
        ["A_OPENSHOTGUN2"] = A_OpenShotgun2,
        ["A_OVERLAY"] = ZD_Overlay,
        ["A_OVERLAYALPHA"] = ZD_OverlayAlpha,
        ["A_OVERLAYFLAGS"] = ZD_OverlayFlags,
        ["A_OVERLAYOFFSET"] = ZD_OverlayOffset,
        ["A_OVERLAYPIVOTALIGN"] = ZD_OverlayPivotAlign,
        ["A_OVERLAYRENDERSTYLE"] = ZD_OverlayRenderstyle,
        ["A_OVERLAYROTATE"] = ZD_OverlayRotate,
        ["A_OVERLAYSCALE"] = ZD_OverlayScale,
        ["A_SPRITEOFFSET"] = ZD_SpriteOffset,
        ["A_ATTACHLIGHTDEF"] = ZD_AttachLightDef,
        ["A_REMOVELIGHT"] = ZD_RemoveLight,
        ["A_PAIN"] = A_Pain,
        ["A_PAINATTACK"] = A_PainAttack,
        ["A_PAINDIE"] = A_PainDie,
        ["A_PLAYSOUND"] = ZD_PlaySound,
        ["A_PLAYSOUNDEX"] = ZD_PlaySoundEx,
        ["A_PLAYWEAPONSOUND"] = ZD_PlayWeaponSound,
        ["A_PLAYERSCREAM"] = A_PlayerScream,
        ["A_PLAYERSKINCHECK"] = ZD_PlayerSkinCheck,
        ["A_POSATTACK"] = A_PosAttack,
        ["A_PRINT"] = A_Print,
        ["A_PRINTBOLD"] = A_PrintBold,
        ["A_PUNCH"] = A_Punch,
        ["A_QUAKE"] = ZD_Quake,
        ["A_QUAKEEX"] = ZD_QuakeEx,
        ["A_QUEUECORPSE"] = ZD_QueueCorpse,
        ["A_RADIUSDAMAGESELF"] = ZD_RadiusDamageSelf,
        ["A_RADIUSGIVE"] = ZD_RadiusGive,
        ["A_RADIUSTHRUST"] = ZD_RadiusThrust,
        ["A_RAILATTACK"] = ZD_RailAttack,
        ["A_RAISE"] = A_Raise,
        ["A_RAISECHILDREN"] = ZD_RaiseChildren,
        ["A_RAISEMASTER"] = ZD_RaiseMaster,
        ["A_RAISESELF"] = ZD_RaiseSelf,
        ["A_RAISESIBLINGS"] = ZD_RaiseSiblings,
        ["A_REFIRE"] = A_ReFire,
        ["A_REARRANGEPOINTERS"] = ZD_RearrangePointers,
        ["A_RECOIL"] = ZD_Recoil,
        ["A_REMOVE"] = ZD_Remove,
        ["A_REMOVECHILDREN"] = ZD_RemoveChildren,
        ["A_REMOVEMASTER"] = ZD_RemoveMaster,
        ["A_REMOVESIBLINGS"] = ZD_RemoveSiblings,
        ["A_REMOVETARGET"] = ZD_RemoveTarget,
        ["A_REMOVETRACER"] = ZD_RemoveTracer,
        ["A_RESETHEALTH"] = ZD_ResetHealth,
        ["A_RESETRELOADCOUNTER"] = ZD_ResetReloadCounter,
        ["A_RESPAWN"] = ZD_Respawn,
        ["A_SPOSATTACK"] = A_SPosAttack,
        ["A_SARGATTACK"] = A_SargAttack,
        ["A_SAW"] = A_Saw,
        ["A_SCALEVELOCITY"] = ZD_ScaleVelocity,
        ["A_SCREAM"] = A_Scream,
        ["A_SCREAMANDUNBLOCK"] = ZD_ScreamAndUnblock,
        ["A_SEEKERMISSILE"] = ZD_SeekerMissile,
        ["A_SELECTWEAPON"] = ZD_SelectWeapon,
        ["A_SENTINELBOB"] = ZD_SentinelBob,
        ["A_SENTINELREFIRE"] = ZD_SentinelRefire,
        ["A_SETANGLE"] = ZD_SetAngle,
        ["A_SETARG"] = ZD_SetArg,
        ["A_SETBLEND"] = ZD_SetBlend,
        ["A_SETCHASETHRESHOLD"] = ZD_SetChaseThreshold,
        ["A_SETCROSSHAIR"] = ZD_SetCrosshair,
        ["A_SETDAMAGE"] = ZD_SetDamage,
        ["A_SETDAMAGETYPE"] = ZD_SetDamageType,
        ["A_SETFLOAT"] = ZD_SetFloat,
        ["A_SETFLOATBOBPHASE"] = ZD_SetFloatBobPhase,
        ["A_SETFLOATSPEED"] = ZD_SetFloatSpeed,
        ["A_SETFLOORCLIP"] = ZD_SetFloorClip,
        ["A_SETFRICTION"] = ZD_SetFriction,
        ["A_SETGRAVITY"] = ZD_SetGravity,
        ["A_SETHEALTH"] = ZD_SetHealth,
        ["A_SETINVENTORY"] = ZD_SetInventory,
        ["SETAMMOCAPACITY"] = ZD_SetAmmoCapacity,
        ["A_SETINVULNERABLE"] = ZD_SetInvulnerable,
        ["A_SETMASS"] = ZD_SetMass,
        ["A_SETMUGSHOTSTATE"] = ZD_SetMugshotState,
        ["A_SETPAINTHRESHOLD"] = ZD_SetPainThreshold,
        ["A_SETPITCH"] = ZD_SetPitch,
        ["A_SETPOINTER"] = ZD_SetPointer,
        ["A_SETREFLECTIVE"] = ZD_SetReflective,
        ["A_SETREFLECTIVEINVULNERABLE"] = ZD_SetReflectiveInvulnerable,
        ["A_SETRENDERSTYLE"] = ZD_SetRenderStyle,
        ["A_SETRIPMAX"] = ZD_SetRipMax,
        ["A_SETRIPMIN"] = ZD_SetRipMin,
        ["A_SETRIPPERLEVEL"] = ZD_SetRipperLevel,
        ["A_SETROLL"] = ZD_SetRoll,
        ["A_SETSCALE"] = ZD_SetScale,
        ["A_SETSHADOW"] = ZD_SetShadow,
        ["A_SETSHOOTABLE"] = ZD_SetShootable,
        ["A_SETSIZE"] = ZD_SetSize,
        ["A_SETSOLID"] = ZD_SetSolid,
        ["A_SETSPECIAL"] = ZD_SetSpecial,
        ["A_SETSPECIES"] = ZD_SetSpecies,
        ["A_SETSPEED"] = ZD_SetSpeed,
        ["A_SETSPRITEANGLE"] = ZD_SetSpriteAngle,
        ["A_SETSPRITEROTATION"] = ZD_SetSpriteRotation,
        ["A_SETTELEFOG"] = ZD_SetTeleFog,
        ["A_SETTICS"] = ZD_SetTics,
        ["A_SETTRANSLATION"] = ZD_SetTranslation,
        ["A_SETTRANSLUCENT"] = ZD_SetTranslucent,
        ["A_SETUSERARRAY"] = ZD_SetUserArray,
        ["A_SETUSERARRAYFLOAT"] = ZD_SetUserArrayFloat,
        ["A_SETUSERVAR"] = ZD_SetUserVar,
        ["A_SETUSERVARFLOAT"] = ZD_SetUserVarFloat,
        ["A_SETVISIBLEROTATION"] = ZD_SetVisibleRotation,
        ["A_SKELFIST"] = A_SkelFist,
        ["A_SKELMISSILE"] = A_SkelMissile,
        ["A_SKELWHOOSH"] = A_SkelWhoosh,
        ["A_SKULLATTACK"] = A_SkullAttack,
        ["A_SKULLPOP"] = ZD_SkullPop,
        ["A_SOUNDPITCH"] = ZD_SoundPitch,
        ["A_SOUNDVOLUME"] = ZD_SoundVolume,
        ["A_SPAWNDEBRIS"] = ZD_SpawnDebris,
        ["A_SPAWNFLY"] = A_SpawnFly,
        ["A_SPAWNITEM"] = ZD_SpawnItem,
        ["A_SPAWNITEMEX"] = ZD_SpawnItemEx,
        ["A_SPAWNPARTICLE"] = ZD_SpawnParticle,
        ["A_SPAWNPARTICLEEX"] = ZD_SpawnParticle,
        ["A_SPAWNPROJECTILE"] = ZD_SpawnProjectile,
        ["A_SPAWNSOUND"] = A_SpawnSound,
        ["A_SPIDREFIRE"] = A_SpidRefire,
        ["A_SPOSATTACKUSEATKSOUND"] = A_SPosAttackUseAtkSound,
        ["A_SPRAYDECAL"] = ZD_SprayDecal,
        ["A_STARTFIRE"] = A_StartFire,
        ["A_STARTSOUND"] = ZD_StartSound,
        ["A_STOP"] = ZD_Stop,
        ["A_STOPALLSOUNDS"] = ZD_StopAllSounds,
        ["A_STOPSOUND"] = ZD_StopSound,
        ["A_STOPSOUNDEX"] = ZD_StopSound,
        ["A_SWAPTELEFOG"] = ZD_SwapTeleFog,
        ["A_TAKEFROMCHILDREN"] = ZD_TakeFromChildren,
        ["A_TAKEFROMSIBLINGS"] = ZD_TakeFromSiblings,
        ["A_TAKEFROMTARGET"] = ZD_TakeFromTarget,
        ["A_TAKEINVENTORY"] = ZD_TakeInventory,
        ["A_TELEPORT"] = ZD_Teleport,
        ["A_THROWGRENADE"] = ZD_ThrowGrenade,
        ["A_TOSSGIB"] = ZD_TossGib,
        ["A_TRACER"] = A_Tracer,
        ["A_TRACER2"] = ZD_Tracer2,
        ["A_TRANSFERPOINTER"] = ZD_TransferPointer,
        ["A_TROOPATTACK"] = A_TroopAttack,
        ["A_TURRETLOOK"] = ZD_TurretLook,
        ["A_UNHIDETHING"] = ZD_UnHideThing,
        ["A_UNSETFLOORCLIP"] = ZD_UnSetFloorClip,
        ["A_UNSETINVULNERABLE"] = ZD_UnSetInvulnerable,
        ["A_UNSETREFLECTIVE"] = ZD_UnSetReflective,
        ["A_UNSETREFLECTIVEINVULNERABLE"] = ZD_UnSetReflectiveInvulnerable,
        ["A_UNSETSHOOTABLE"] = ZD_UnSetShootable,
        ["A_UNSETFLOAT"] = ZD_UnSetFloat,
        ["A_UNSETSOLID"] = ZD_UnSetSolid,
        ["A_VILEATTACK"] = A_VileAttack,
        ["A_VILECHASE"] = A_VileChase,
        ["A_VILESTART"] = A_VileStart,
        ["A_VILETARGET"] = A_VileTarget,
        ["A_WANDER"] = ZD_Wander,
        ["A_WARP"] = ZD_Warp,
        ["A_WEAPONOFFSET"] = ZD_WeaponOffset,
        ["A_WEAPONREADY"] = A_WeaponReady,
        ["A_WEAVE"] = ZD_Weave,
        ["A_WOLFATTACK"] = ZD_WolfAttack,
        ["A_XSCREAM"] = A_XScream,
        ["A_ZOOMFACTOR"] = ZD_ZoomFactor,
        ["HEALTHING"] = HealThing,
        ["A_RandomJump"] = A_RandomJump,
        ["A_LineEffect"] = A_LineEffect,
        ["A_Spawn"] = A_Spawn,
        ["A_Face"] = A_Face,
        ["A_Turn"] = A_Turn,
        ["A_Scratch"] = A_Scratch,
        ["A_WeaponProjectile"] = A_WeaponProjectile,
        ["A_WeaponBulletAttack"] = A_WeaponBulletAttack,
        ["A_WeaponMeleeAttack"] = A_WeaponMeleeAttack,
        ["A_WeaponSound"] = A_WeaponSound,
        ["A_WeaponJump"] = A_WeaponJump,
        ["A_ConsumeAmmo"] = A_ConsumeAmmo,
        ["A_CheckAmmo"] = A_CheckAmmo,
        ["A_RefireTo"] = A_RefireTo,
        ["A_GunFlashTo"] = A_GunFlashTo,
        ["A_WeaponAlert"] = A_WeaponAlert,
        ["A_SpawnObject"] = A_SpawnObject,
        ["A_MonsterProjectile"] = A_MonsterProjectile,
        ["A_MonsterBulletAttack"] = A_MonsterBulletAttack,
        ["A_MonsterMeleeAttack"] = A_MonsterMeleeAttack,
        ["A_RadiusDamage"] = A_RadiusDamage,
        ["A_NoiseAlert"] = A_NoiseAlert,
        ["A_HealChase"] = A_HealChase,
        ["A_JumpIfTargetCloser"] = A_JumpIfTargetCloser,
        ["A_AddFlags"] = A_AddFlags,
        ["A_RemoveFlags"] = A_RemoveFlags,
        ["A_SeekTracer"] = A_SeekTracer,
        ["A_FindTracer"] = A_FindTracer,
        ["A_ClearTracer"] = A_ClearTracer,
        ["A_JumpIfHealthBelow"] = A_JumpIfHealthBelow,
        ["A_JumpIfTargetInSight"] = A_JumpIfTargetInSight,
        ["A_JumpIfTracerInSight"] = A_JumpIfTracerInSight,
        ["A_JumpIfFlagsSet"] = A_JumpIfFlagsSet,
        ["A_FireRailGun"] = A_FireRailGun
    };

    public static ActionFunction? Find(string? actionFuncName, bool warnIfMissing = true)
    {
        if (actionFuncName != null)
        {
            if (ActionFunctions.TryGetValue(actionFuncName, out ActionFunction? func))
                return func;
            if (warnIfMissing)
                Log.Warn("Unable to find action function: {0}", actionFuncName);
        }

        return null;
    }

    private static void ACS_NamedExecute(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedExecuteAlways(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedExecuteWithResult(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedLockedExecute(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedLockedExecuteDoor(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedSuspend(Entity entity)
    {
        // TODO
    }

    private static void ACS_NamedTerminate(Entity entity)
    {
        // TODO
    }

    private static void A_ActiveAndUnblock(Entity entity)
    {
        // TODO
    }

    private static void A_ActiveSound(Entity entity)
    {
        // TODO
    }

    private static void A_AlertMonsters(Entity entity)
    {
        // TODO
    }

    private static void A_BFGSound(Entity entity)
    {
        if (entity.IsPlayer)
            WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/bfgf",
                new SoundParams(entity, channel: entity.WeaponSoundChannel,
                context: new SoundContext(SoundEventType.WeaponFired, ushort.MaxValue, 0, 300)));
    }

    private static void A_BFGSpray(Entity entity)
    {
        var owner = entity.Owner();
        if (owner == null)
            return;

        var args = GetActionArgs(entity);
        EntityDefinition sprayDef = WorldStatic.BFGExtra;
        int numRays = 40;
        int diceCount = 15;
        double fovRad = MathHelper.HalfPi;
        double maxDist = Constants.EntityShootDistance;
        int fixedDmg = 0;

        if (args.Count > 0)
        {
            string sprayType = args.GetString(0);
            if (!string.IsNullOrEmpty(sprayType))
                sprayDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(sprayType) ?? WorldStatic.BFGExtra;
            if (args.Count > 1) numRays = Math.Clamp(args.EvalInt(1, entity, 40), 1, 256);
            if (args.Count > 2) diceCount = Math.Clamp(args.EvalInt(2, entity, 15), 1, 100);
            if (args.Count > 3) fovRad = Math.Clamp(args.EvalDouble(3, entity, 90.0), 1.0, 360.0) * DegToRad;
            if (args.Count > 4 && args.EvalDouble(4, entity, 0.0) > 0) maxDist = args.EvalDouble(4, entity, Constants.EntityShootDistance);
            if (args.Count > 6) fixedDmg = Math.Max(0, args.EvalInt(6, entity, 0));
        }

        for (int i = 0; i < numRays; i++)
        {
            double angle = entity.AngleRadians - (fovRad * 0.5) + (fovRad / numRays * i);
            if (!WorldStatic.World.GetAutoAimEntity(owner, owner.HitscanAttackPos, angle, maxDist, out _,
                out Entity? hitEntity) || hitEntity == null)
                continue;

            int damage = fixedDmg;
            if (damage <= 0)
            {
                for (int j = 0; j < diceCount; j++)
                    damage += (WorldStatic.Random.NextByte() & 7) + 1;
            }

            WorldStatic.World.DamageEntity(hitEntity, entity, damage, DamageType.Normal, Thrust.Horizontal);
            WorldStatic.EntityManager.Create(sprayDef, hitEntity.CenterPoint, 0, 0, 0, default);
        }
    }

    private static void A_BabyMetal(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "baby/walk", new SoundParams(entity));
    }

    private static void A_BarrelDestroy(Entity entity)
    {
        entity.Flags.ClearSolid();
        entity.SyncBlockmapPhysicsState();

        // GZDoom/UZDoom semantics: destroy the barrel once its explosion finishes unless
        // barrel respawning (sv_barrelrespawn / dmflags2 DF2_BARRELS_RESPAWN) is enabled,
        // in which case hide the sprite during the respawn countdown.
        bool respawnBarrels = false;
        var rt = WorldStatic.World.ZScriptRuntime;
        if (rt != null)
        {
            if (rt.TryGetCVar("sv_barrelrespawn", out var barrelCvar) && barrelCvar.BoolValue)
                respawnBarrels = true;
            else if (rt.TryGetCVar("dmflags2", out var dm2Cvar) && (dm2Cvar.IntValue & 0x00000004) != 0)
                respawnBarrels = true;
        }

        if (respawnBarrels)
            entity.Flags.SetInvisible();
        else
            WorldStatic.EntityManager.Destroy(entity);
    }

    private static void A_BasicAttack(Entity entity)
    {
        // TODO
    }

    private static void A_BetaSkullAttack(Entity entity)
    {
        // TODO
    }

    private static void A_BishopMissileWeave(Entity entity)
    {
        // TODO
    }

    private static void A_BossDeath(Entity entity)
    {
        WorldStatic.World.BossDeath(entity);
    }

    private static void A_BrainAwake(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "brain/sight",
            new SoundParams(entity, false, Attenuation.None));
    }

    private static void A_BrainDie(Entity entity)
    {
        WorldStatic.World.ExitLevel(ExitLevelArgs.NextMap());
    }

    private static void A_BrainExplode(Entity entity)
    {
        Vec3D pos = new Vec3D(entity.Position.X + (WorldStatic.Random.NextDiff() * 0.03125),
            entity.Position.Y, 128 + (WorldStatic.Random.NextByte() * 2));
        BrainExplodeRocket(entity, pos);
    }

    private static void A_BrainPain(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "brain/pain",
            new SoundParams(entity, false, Attenuation.None));
    }

    private static void A_BrainScream(Entity entity)
    {
        for (double x = entity.Position.X - 196; x < entity.Position.X + 320; x += 8)
        {
            Vec3D pos = new Vec3D(x, entity.Position.Y - 320, 128 + WorldStatic.Random.NextByte() + 1);
            BrainExplodeRocket(entity, pos);
        }

        WorldStatic.SoundManager.CreateSoundOn(entity, "brain/death",
            new SoundParams(entity, false, Attenuation.None));
    }

    private static void BrainExplodeRocket(Entity entity, in Vec3D pos)
    {
        Entity? rocket = WorldStatic.EntityManager.Create(WorldStatic.BossRocket, pos, 0, 0, 0, default);
        if (rocket != null)
        {
            rocket.SetRandomizeTicks(7);
            rocket.Velocity.Z = (WorldStatic.Random.NextByte() << 9) / 65536.0;
        }
    }

    private static void A_BrainSpit(Entity entity)
    {
        Entity[] targets = WorldStatic.World.GetBossTargets();
        if (targets.Length == 0)
            return;

        Entity target = targets[WorldStatic.World.CurrentBossTarget++];
        WorldStatic.World.CurrentBossTarget %= targets.Length;

        double pitch = entity.PitchTo(target);
        Entity? spawnShot = WorldStatic.World.FireProjectile(entity, entity.AngleRadians, pitch, 0.0, false, WorldStatic.SpawnShot, out _);

        if (spawnShot != null)
        {
            spawnShot.SetFriendlyFlag(entity.Flags.Friendly());
            double distance = entity.Position.Distance(target.Position);
            double speed = spawnShot.Definition.Properties.MissileMovementSpeed;
            double reactionTime = distance / speed;

            spawnShot.AngleRadians = entity.Position.Angle(target.Position);
            spawnShot.Velocity = Vec3D.UnitSphere(spawnShot.AngleRadians, pitch) * speed;
            spawnShot.SetTarget(target);
            spawnShot.ReactionTime = (int)reactionTime;
            spawnShot.Flags.SetBossSpawnShot();
        }

        WorldStatic.SoundManager.CreateSoundOn(entity, "brain/spit",
            new SoundParams(entity, false, Attenuation.None));
    }

    public static void A_SpawnFly(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
        {
            WorldStatic.EntityManager.Destroy(entity);
            return;
        }

        if (entity.ReactionTime > 0)
            return;

        WorldStatic.EntityManager.Create(WorldStatic.ArchvileFire, target.Position, 0, 0, 0, default);
        WorldStatic.SoundManager.CreateSoundOn(target, "misc/teleport",
            new SoundParams(entity));

        Entity? enemy = WorldStatic.EntityManager.Create(GetRandomBossSpawn(WorldStatic.Random), target.Position);
        if (enemy != null)
        {
            enemy.SetFriendlyFlag(entity.Flags.Friendly());
            enemy.SetNewTarget(true);
            if (WorldStatic.MbfTelefrag || WorldStatic.World.MapInfo.HasOption(MapOptions.AllowMonsterTelefrags))
                WorldStatic.World.TelefragBlockingEntities(enemy);
        }

        WorldStatic.EntityManager.Destroy(entity);
    }

    private static string GetRandomBossSpawn(IRandom random)
    {
        int value = random.NextByte();
        if (value < 50)
            return "DoomImp";
        else if (value < 90)
            return "Demon";
        else if (value < 120)
            return "Spectre";
        else if (value < 130)
            return "PainElemental";
        else if (value < 160)
            return "Cacodemon";
        else if (value < 162)
            return "Archvile";
        else if (value < 172)
            return "Revenant";
        else if (value < 192)
            return "Arachnotron";
        else if (value < 222)
            return "Fatso";
        else if (value < 246)
            return "HellKnight";

        return "BaronOfHell";
    }

    private static void A_BruisAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        if (entity.InMeleeRange(target))
        {
            int damage = ((WorldStatic.Random.NextByte() % 8) + 1) * 10;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
            WorldStatic.SoundManager.CreateSoundOn(entity, "baron/melee", new SoundParams(entity));
            return;
        }

        if (WorldStatic.BaronBall != null)
            FireEnemyProjectile(entity, target, WorldStatic.BaronBall);
    }

    private static void A_BspiAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        if (WorldStatic.ArachnotronPlasma != null)
            FireEnemyProjectile(entity, target, WorldStatic.ArachnotronPlasma);
    }

    private static void A_BulletAttack(Entity entity)
    {
        // TODO
    }

    private static void A_Burst(Entity entity)
    {
        // TODO
    }

    private static void A_CPosAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, "chainguy/attack", new(entity));
        A_FaceTarget(entity);

        WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, Constants.EntityShootDistance, out double pitch, out _);

        double angle = entity.AngleRadians + WorldStatic.Random.NextDiff() * Constants.PosRandomSpread / 255;
        WorldStatic.World.FireHitscan(entity, angle, pitch, Constants.EntityShootDistance, 3 * ((WorldStatic.Random.NextByte() % 5) + 1));
    }

    private static void A_CPosRefire(Entity entity)
    {
        Refire(entity, 40);
    }

    private static void A_CStaffMissileSlither(Entity entity)
    {
        // TODO
    }

    private static void A_CentaurDefend(Entity entity)
    {
        // TODO
    }

    private static void A_ChangeCountFlags(Entity entity)
    {
        // TODO
    }

    private static void A_ChangeFlag(Entity entity)
    {
        // TODO
    }

    private static void A_ChangeVelocity(Entity entity)
    {
        // TODO
    }

    private const int ChfFastChase = 1;
    private const int ChfNoPlayActive = 2;
    private const int ChfDontMove = 16;
    private const int ChfNoDirectionTurn = 64;
    private const int ChfDontIdle = 512;
    private const int ChfDontTurn = 1024;

    public static void A_Chase(Entity entity)
    {
        int? meleeState = entity.Definition.MeleeState;
        int? missileState = entity.Definition.MissileState;
        int chaseFlags = 0;

        if (FrameState.CurrentActionFrame is { } currentFrame &&
            currentFrame.ActionFunction == A_Chase &&
            currentFrame.Args.Count > 0)
        {
            var args = currentFrame.Args;
            meleeState = ResolveChaseStateArg(entity, args.GetString(0), entity.Definition.MeleeState);
            if (args.Count > 1)
                missileState = ResolveChaseStateArg(entity, args.GetString(1), entity.Definition.MissileState);
            if (args.Count > 2)
                chaseFlags = args.EvalInt(2, entity, 0);
        }

        A_ChaseCore(entity, meleeState, missileState, chaseFlags);
    }

    public static void A_Chase(Entity entity, string? meleeArg, string? missileArg, int chaseFlags)
    {
        int? meleeState = ResolveChaseStateArg(entity, meleeArg ?? string.Empty, entity.Definition.MeleeState);
        int? missileState = ResolveChaseStateArg(entity, missileArg ?? string.Empty, entity.Definition.MissileState);
        A_ChaseCore(entity, meleeState, missileState, chaseFlags);
    }

    public static void A_Chase(Entity entity, int? meleeState, int? missileState, int chaseFlags)
    {
        A_ChaseCore(entity, meleeState, missileState, chaseFlags);
    }

    private static bool TryFinishCorruptedCorpseDeath(Entity entity)
    {
        if (!entity.Flags.IsMonster() || !entity.Flags.Corpse() || entity.Flags.Shootable())
            return false;

        entity.Flags.ClearSolid();
        entity.SyncBlockmapPhysicsState();
        entity.Flags.ClearSkullfly();
        entity.Velocity = Vec3D.Zero;
        if (entity.Definition.DeathState.HasValue)
            entity.FrameState.SetFrameIndex(entity, entity.Definition.DeathState.Value);
        else
            WorldStatic.EntityManager.Destroy(entity);
        return true;
    }

    private static void TryRestoreCorruptedUnshootableMonster(Entity entity, int? meleeState, int? missileState)
    {
        if (entity.IsDead() ||
            entity.Flags.Corpse() ||
            entity.Flags.Dormant() ||
            entity.Flags.Shootable() ||
            (meleeState == null && missileState == null) ||
            !entity.Flags.IsMonster() ||
            !entity.Definition.Flags.Shootable() ||
            !entity.Definition.Flags.CountKill() ||
            entity.Definition.Flags.Friendly())
        {
            return;
        }

        entity.Flags.SetShootable();
        entity.SyncBlockmapPhysicsState();
        if ((entity.Definition.ZDoomFlags & ZDoomEntityFlags.NoPain) == 0)
        {
            entity.ScriptNoPain = false;
            entity.ZDoomFlags &= ~ZDoomEntityFlags.NoPain;
        }
    }

    private static void A_ChaseCore(Entity entity, int? meleeState, int? missileState, int chaseFlags)
    {
        // Match GZDoom's MF7_INCHASE re-entrancy guard in A_DoChase: prevents infinite recursion
        // when A_Chase -> SetIdle/SetSpawnState (or Missile -> See) re-enters a Spawn/See state
        // whose 0-tic prefix leads directly back into A_Chase (e.g. Brutal Doom's Marine_*Pathfinder).
        if (entity.IsDisposed || entity.InChase)
            return;

        entity.InChase = true;
        try
        {
            A_ChaseCoreInner(entity, meleeState, missileState, chaseFlags);
        }
        finally
        {
            entity.InChase = false;
        }
    }

    private static void A_ChaseCoreInner(Entity entity, int? meleeState, int? missileState, int chaseFlags)
    {
        if (entity.IsDead() && TryFinishCorruptedCorpseDeath(entity))
            return;

        TryRestoreCorruptedUnshootableMonster(entity, meleeState, missileState);

        bool allowDirectionTurn = (chaseFlags & (ChfNoDirectionTurn | ChfDontTurn)) == 0;

        entity.Flags.ClearAttacking();
        if (entity.ReactionTime > 0)
            entity.ReactionTime -= entity.SlowTickMultiplier;

        var target = entity.Target();
        if (entity.Threshold > 0)
        {
            if (target == null || target.IsDead())
                entity.Threshold = 0;
            else
                entity.Threshold -= entity.SlowTickMultiplier;
        }

        if (entity.SlowTickMultiplier <= 1 && allowDirectionTurn)
            entity.TurnTowardsMovementDirection();

        if (target == null || target.IsDead())
        {
            if (!entity.SetNewTarget(true))
            {
                // Never abort to Idle if the actor is already dead (e.g. Brutal Doom dying Demon A_Chase("","")),
                // or if a live hostile monster temporarily cleared SHOOTABLE during a non-attacking A_Chase("","")
                // sequence (e.g. Brutal Doom Revenant/Baron FatalityImp/FatalityZombieman/FatalitySergeant),
                // which would skip its cleanup frames (A_ChangeFlag("SHOOTABLE", 1) / A_ChangeFlag("NOPAIN", 0))
                // and strand the monster permanently invulnerable.
                bool suppressIdle = (chaseFlags & ChfDontIdle) != 0 ||
                    entity.IsDead() ||
                    (meleeState == null && missileState == null &&
                     entity.Flags.IsMonster() && !entity.Flags.Friendly() &&
                     entity.Definition.Flags.Shootable() && !entity.Flags.Shootable());
                if (!suppressIdle)
                    entity.SetIdleState();
            }
            return;
        }

        if (target != null && entity.IsFriend(target))
            entity.SetNewTarget(true);

        if (target != null &&
            !target.IsPlayer &&
            !WorldStatic.World.IsTotalInfighting &&
            entity.CannotHarmSameSpecies() &&
            !target.Flags.DoHarmSpecies())
        {
            string s1 = entity.GetSpeciesName();
            string s2 = target.GetSpeciesName();
            if (ReferenceEquals(s1, s2) || string.Equals(s1, s2, StringComparison.OrdinalIgnoreCase))
            {
                entity.SetTarget(null);
                entity.Threshold = 0;
                if (!entity.SetNewTarget(true) && (chaseFlags & ChfDontIdle) == 0 && !entity.IsDead())
                    entity.SetIdleState();
                return;
            }
        }

        if (entity.Flags.JustAttacked())
        {
            entity.Flags.ClearJustAttacked();
            if (!WorldStatic.IsFastMonsters && (chaseFlags & ChfDontMove) == 0)
                entity.SetNewChaseDirection();
            return;
        }

        if (chaseFlags == 0 &&
            (entity.ClosetFlags & ClosetFlags.ClosetChase) == 0 &&
            CanEnterMonsterCloset(entity))
        {
            entity.SetClosetChase();
            return;
        }

        if ((chaseFlags & ChfFastChase) != 0 && target != null && !target.IsDead() &&
            WorldStatic.Random.NextByte() < 32 && !entity.IsFrozen())
        {
            double strafeAngle = entity.AngleRadians + ((WorldStatic.Random.NextByte() & 1) == 0 ? MathHelper.HalfPi : -MathHelper.HalfPi);
            double spd = Math.Max(4.0, entity.MonsterMovementSpeed);
            entity.Velocity.X += Math.Cos(strafeAngle) * spd * 0.5;
            entity.Velocity.Y += Math.Sin(strafeAngle) * spd * 0.5;
        }

        if (target != null && meleeState != null && entity.InMeleeRange(target))
        {
            entity.Flags.SetAttacking();
            entity.PlayAttackSound();
            entity.FrameState.SetFrameIndex(entity, meleeState.Value);
            return;
        }

        if (entity.IsDisposed)
            return;

        // Set the Move Count to 1 so that the attack happens on the next A_Chase call. Otherwise the monster will attack more often than normal.
        if (entity.MoveCount > 1 && entity.SlowTickMultiplier > 1)
            entity.MoveCount = Math.Clamp(entity.MoveCount - entity.SlowTickMultiplier, 1, int.MaxValue);

        if ((entity.MoveCount == 0 || WorldStatic.IsFastMonsters) &&
            missileState != null && entity.CheckMissileRange())
        {
            entity.Flags.SetAttacking();
            entity.Flags.SetJustAttacked();
            entity.FrameState.SetFrameIndex(entity, missileState.Value);
        }
        else if ((chaseFlags & ChfNoPlayActive) == 0 && WorldStatic.Random.NextByte() < 3)
        {
            entity.PlayActiveSound();
        }

        if (entity.IsDisposed || (chaseFlags & ChfDontMove) != 0)
            return;

        entity.MoveCount--;

        if (entity.MoveCount < 0 || !entity.MoveEnemy(out TryMoveData? _))
        {
            entity.SetNewChaseDirection();
            // Need to turn here if slow ticking, otherwise monsters will slide in directions they aren't facing.
            if (entity.SlowTickMultiplier > 1 && allowDirectionTurn)
                entity.SetToMovementDirection();
        }
    }

    internal static int? ResolveChaseStateArg(Entity entity, string stateArg, int? defaultState)
    {
        if (string.IsNullOrEmpty(stateArg) ||
            stateArg.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            stateArg.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            stateArg == "0")
        {
            return null;
        }

        if (stateArg.Equals("_a_chase_default", StringComparison.OrdinalIgnoreCase))
            return defaultState;

        if (entity.Definition.States.Labels.TryGetValue(stateArg, out int labelIdx))
            return labelIdx;

        if (stateArg.Equals("Melee", StringComparison.OrdinalIgnoreCase))
            return entity.Definition.MeleeState;
        if (stateArg.Equals("Missile", StringComparison.OrdinalIgnoreCase))
            return entity.Definition.MissileState;

        return null;
    }

    private static void A_CheckBlock(Entity entity)
    {
        // TODO
    }

    private static void A_CheckCeiling(Entity entity)
    {
        // TODO
    }

    private static void A_CheckFlag(Entity entity)
    {
        // TODO
    }

    private static void A_CheckFloor(Entity entity)
    {
        // TODO
    }

    private static void A_CheckForReload(Entity entity)
    {
        // TODO
    }

    private static void A_CheckForResurrection(Entity entity)
    {
        // TODO
    }

    private static void A_CheckLOF(Entity entity)
    {
        // TODO
    }

    private static void A_CheckPlayerDone(Entity entity)
    {
        // TODO
    }

    private static void A_CheckProximity(Entity entity)
    {
        // TODO
    }

    private static void A_CheckRange(Entity entity)
    {
        // TODO
    }

    private static void A_CheckReload(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        bool isAlt = player.Weapon?.IsAltFire == true;
        if (player.CheckAmmo(isAlt))
            return;

        if (isAlt && player.CheckAmmo())
            return;

        player.ForceLowerWeapon(true);
        if (player.PendingWeapon == null)
            player.TrySwitchWeapon();
    }

    private static void A_CheckSight(Entity entity)
    {
        // TODO
    }

    private static void A_CheckSightOrRange(Entity entity)
    {
        // TODO
    }

    private static void A_CheckSpecies(Entity entity)
    {
        // TODO
    }

    private static void A_CheckTerrain(Entity entity)
    {
        // TODO
    }

    private static void A_ClearLastHeard(Entity entity)
    {
        // TODO
    }

    private static void A_ClearOverlays(Entity entity)
    {
        // TODO
    }

    private static void A_ClearReFire(Entity entity)
    {
        // TODO
    }

    private static void A_ClearShadow(Entity entity)
    {
        // TODO
    }

    private static void A_ClearSoundTarget(Entity entity)
    {
        // TODO
    }

    private static void A_ClearTarget(Entity entity)
    {
        // TODO
    }

    private static void A_CloseShotgun2(Entity entity)
    {
        WorldStatic.World.SoundManager.CreateSoundOn(entity, "weapons/sshotc",
            new SoundParams(entity, channel: entity.WeaponSoundChannel));
        A_ReFire(entity);
    }

    private static void A_ComboAttack(Entity entity)
    {
        // TODO
    }

    private static void A_CopyFriendliness(Entity entity)
    {
        // TODO
    }

    private static void A_CopySpriteFrame(Entity entity)
    {
        // TODO
    }

    private static void A_Countdown(Entity entity)
    {
        // TODO
    }

    private static void A_CountdownArg(Entity entity)
    {
        // TODO
    }

    private static void A_CustomBulletAttack(Entity entity)
    {
        // TODO
    }

    private static void A_CustomComboAttack(Entity entity)
    {
        // TODO
    }

    private static void A_CustomMeleeAttack(Entity entity)
    {
        // TODO
    }

    private static void A_CustomMissile(Entity entity)
    {
        // TODO
    }

    private static void A_CustomPunch(Entity entity)
    {
        // TODO
    }

    private static void A_CustomRailgun(Entity entity)
    {
        // TODO
    }

    private static void A_CyberAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        FireEnemyProjectile(entity, target, WorldStatic.Rocket);
    }

    private static void A_DamageChildren(Entity entity)
    {
        // TODO
    }

    private static void A_DamageMaster(Entity entity)
    {
        // TODO
    }

    private static void A_DamageSelf(Entity entity)
    {
        // TODO
    }

    private static void A_DamageSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_DamageTarget(Entity entity)
    {
        // TODO
    }

    private static void A_DamageTracer(Entity entity)
    {
        // TODO
    }

    private static void A_DeQueueCorpse(Entity entity) => WorldStatic.EntityManager.DeQueueCorpse(entity);

    private static void A_DropInventory(Entity entity)
    {
        // TODO
    }

    private static void A_DropItem(Entity entity)
    {
        // TODO
    }

    private static void A_DualPainAttack(Entity entity)
    {
        // TODO
    }

    public static Entity? ResolveOriginator(Entity? entity)
    {
        Entity? current = entity;
        for (int depth = 0; depth < 8 && current != null; depth++)
        {
            if (current.IsDisposed)
                return null;

            Entity? owner = current.Owner();
            if (owner == null || ReferenceEquals(owner, current) || owner.IsDisposed)
                return current;

            current = owner;
        }

        return current != null && !current.IsDisposed ? current : null;
    }

    public static void A_Explode(Entity entity)
    {
        if (GetActionFrame(entity).ActionFunction != A_Explode)
        {
            ExplodeDefault(entity);
            return;
        }

        var args = GetActionArgs(entity);
        if (args.Count == 0)
        {
            ExplodeDefault(entity);
            return;
        }

        // ZDoom signature: A_Explode(damage, distance, flags, alert, fulldamagedistance, nails, naildamage, pufftype, damagetype)
        int argDamage = args.EvalInt(0, entity, -1);
        int argDistance = args.Count > 1 ? args.EvalInt(1, entity, -1) : -1;
        int argFlags = args.Count > 2 ? args.EvalInt(2, entity, 1) : 1; // XF_HURTSOURCE = 1
        bool argAlert = args.Count > 3 && args.EvalBool(3, entity, false);
        int argFullDamageDistance = args.Count > 4 ? Math.Max(0, args.EvalInt(4, entity, 0)) : 0;
        string? argDamageType = args.Count > 8 ? args.GetString(8) : null;
        if (string.IsNullOrWhiteSpace(argDamageType) || argDamageType.Equals("none", StringComparison.OrdinalIgnoreCase))
            argDamageType = null;

        ExecuteExplode(entity, argDamage, argDistance, argFlags, argAlert, argFullDamageDistance, useZDoomFalloff: true, customDamageType: argDamageType);
    }

    private static void ExplodeDefault(Entity entity)
    {
        int? propDamage = entity.Definition.Properties.ExplosionDamage;
        int? propRadius = entity.Definition.Properties.ExplosionRadius;
        if (!propDamage.HasValue && !propRadius.HasValue)
        {
            // Preserve exact vanilla/Dehacked/MBF behavior when no DECORATE arguments or ExplosionDamage/Radius properties are present.
            Entity? attackSource = ResolveOriginator(entity.Owner()) ?? entity.Target();
            WorldStatic.World.RadiusExplosion(entity, attackSource ?? entity, 128, 128);
            return;
        }

        int damage = propDamage ?? 128;
        int distance = propRadius ?? damage;
        ExecuteExplode(entity, damage, distance, flags: 1, alert: false, fullDamageDistance: 0, useZDoomFalloff: true);
    }

    public static void ExecuteExplode(Entity entity, int damage, int distance, int flags, bool alert, int fullDamageDistance, bool useZDoomFalloff, string? customDamageType = null)
    {
        if (damage < 0)
        {
            damage = entity.Definition.Properties.ExplosionDamage ?? 128;
            distance = entity.Definition.Properties.ExplosionRadius ?? damage;
            flags = 1; // XF_HURTSOURCE
            alert = false;
        }

        if (distance <= 0)
            distance = damage;

        bool hurtSource = (flags & 1) != 0;   // XF_HURTSOURCE
        bool notMissile = (flags & 4) != 0;   // XF_NOTMISSILE
        bool thrustless = (flags & 64) != 0;  // XF_THRUSTLESS
        bool circular = (flags & 256) != 0;   // XF_CIRCULAR

        // Pass through originator if set (projectile/sub-explosion/puff), or who shot a barrel (Target).
        // XF_NOTMISSILE or a player calling A_Explode directly from a weapon state treats the caller itself as the attack source.
        Entity? attackSource = (notMissile || entity.IsPlayer)
            ? entity
            : (ResolveOriginator(entity.Owner()) ?? entity.Target());

        if (damage > 0 && distance > 0)
        {
            entity.World.RadiusExplosion(entity, attackSource, distance, damage,
                hurtSource: hurtSource, fullDamageDistance: fullDamageDistance,
                thrustless: thrustless, circular: circular, zdoomFalloff: useZDoomFalloff,
                customDamageType: customDamageType);
        }

        if (alert && attackSource != null && attackSource.IsPlayer)
            entity.World.NoiseAlert(attackSource, entity);
    }

    private static void A_ExtChase(Entity entity)
    {
        // TODO
    }

    private static void A_FLoopActiveSound(Entity entity) => ZD_FLoopActiveSound(entity);

    private static void A_FaceMaster(Entity entity)
    {
        // TODO
    }

    private static void A_FaceMovementDirection(Entity entity)
    {
        // TODO
    }

    public static void A_FaceTarget(Entity entity)
    {
        if (GetActionFrame(entity).ActionFunction == A_FaceTarget)
        {
            var args = GetActionArgs(entity);
            if (args.Count > 0)
            {
                double maxTurn = args.EvalDouble(0, entity, 0.0) * DegToRad;
                double maxPitch = args.Count > 1 ? args.EvalDouble(1, entity, 270.0) * DegToRad : 270.0 * DegToRad;
                double angOfs = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) * DegToRad : 0.0;
                double pitchOfs = args.Count > 3 ? -args.EvalDouble(3, entity, 0.0) * DegToRad : 0.0;
                FaceTarget(entity, maxTurn, maxPitch, angOfs, pitchOfs);
                return;
            }
        }

        FaceTarget(entity);
    }

    public static void FaceTarget(Entity entity, double maxTurnRad = 0.0, double maxPitchRad = 270.0 * DegToRad, double angOfsRad = 0.0, double pitchOfsRad = 0.0)
    {
        var target = entity.Target();
        if (target == null)
            return;

        entity.EnsureAngleInterpolationCurrent();
        entity.Flags.ClearAmbush();
        double desiredAngle = entity.Position.Angle(target.Position);
        if (target.Flags.Shadow())
            desiredAngle += WorldStatic.Random.NextDiff() * Constants.ShadowRandomSpread / 255;

        if (angOfsRad != 0.0)
            desiredAngle = MathHelper.GetPositiveAngle(desiredAngle + angOfsRad);

        if (maxTurnRad > 0.0)
        {
            double diff = MathHelper.GetNormalAngle(desiredAngle - entity.AngleRadians);
            entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians + Math.Clamp(diff, -maxTurnRad, maxTurnRad));
        }
        else
        {
            entity.AngleRadians = desiredAngle;
        }

        if (maxPitchRad > 0.0 && maxPitchRad < Math.PI)
        {
            double desiredPitch = Math.Clamp(entity.PitchTo(target) + pitchOfsRad, -1.45, 1.45);
            double pdiff = desiredPitch - entity.PitchRadians;
            entity.PitchRadians = Math.Clamp(entity.PitchRadians + Math.Clamp(pdiff, -maxPitchRad, maxPitchRad), -1.45, 1.45);
        }
    }

    private static void A_FaceTracer(Entity entity)
    {
        // TODO
    }

    private static void A_FadeIn(Entity entity)
    {
        // TODO
    }

    private static void A_FadeOut(Entity entity)
    {
        // TODO
    }

    private static void A_FadeTo(Entity entity)
    {
        // TODO
    }

    private static void A_Fall(Entity entity)
    {
        A_NoBlocking(entity);
    }

    private static void A_FastChase(Entity entity)
    {
        // TODO
    }

    private static void A_FatAttack1(Entity entity)
    {
        FatAttack(entity, 0.0, Constants.MancSpread);
    }

    private static void A_FatAttack2(Entity entity)
    {
        FatAttack(entity, 0.0, -Constants.MancSpread * 2);
    }

    private static void A_FatAttack3(Entity entity)
    {
        FatAttack(entity, -Constants.MancSpread / 2, Constants.MancSpread / 2);
    }

    private static void FatAttack(Entity entity, double fireSpread1, double fireSpread2)
    {
        var target = entity.Target();
        if (target == null)
            return;

        var args = GetActionArgs(entity);
        EntityDefinition? projDef = WorldStatic.FatShot;
        if (args.Count > 0)
        {
            string spawnType = args.GetString(0);
            if (!string.IsNullOrEmpty(spawnType) && !spawnType.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                projDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(spawnType);
                if (projDef == null)
                    return;
            }
        }
        if (projDef == null)
            return;

        A_FaceTarget(entity);
        double baseAngle = entity.AngleRadians;

        entity.AngleRadians = baseAngle + fireSpread1;
        FireEnemyProjectile(entity, target, projDef);

        entity.AngleRadians = baseAngle + fireSpread2;
        FireEnemyProjectile(entity, target, projDef);

        entity.AngleRadians = baseAngle;
    }

    private static void A_FatRaise(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        WorldStatic.SoundManager.CreateSoundOn(entity, "fatso/raiseguns", new SoundParams(entity));
    }

    private static void A_Fire(Entity entity)
    {
        var target = entity.Target();
        var tracer = entity.Tracer();
        if (target == null || tracer == null)
            return;

        if (!WorldStatic.World.CheckLineOfSight(target, tracer))
            return;

        var newPos = tracer.Position;
        var unit = Vec2D.UnitCircle(tracer.AngleRadians);
        newPos.X += unit.X * 24;
        newPos.Y += unit.Y * 24;

        entity.UnlinkFromWorld();
        entity.Position = newPos;
        entity.PrevPosition = newPos;
        WorldStatic.World.PhysicsManager.LinkToWorld(entity);
    }

    private static void A_FireAssaultGun(Entity entity)
    {
        // TODO
    }

    private static void A_FireBFG(Entity entity)
    {
        if (entity.PlayerObj == null || WorldStatic.BFGBall == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(WorldStatic.WeaponBfg?.Properties.Weapons.AmmoUse ?? 40);
        WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PlayerObj.PitchRadians, Constants.EntityShootDistance,
            WorldStatic.World.Config.Game.AutoAim, WorldStatic.BFGBall, out _);
    }

    private static void A_FireBullets(Entity entity)
    {
        // TODO
    }

    private static void A_FireCGun(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        if (!entity.PlayerObj.CheckAmmo())
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(1);
        WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/pistol",
            new SoundParams(entity, channel: entity.WeaponSoundChannel,
            context: new SoundContext(SoundEventType.WeaponFired, 0, ushort.MaxValue, 100)));

        if (entity.PlayerObj.Weapon != null)
        {
            var frame = entity.PlayerObj.Weapon.FrameState.Frame;
            int offset = 0;
            if (WorldStatic.Dehacked)
            {
                // Use vanilla frame index calculation for dehacked
                if (frame.VanillaIndex >= (int)ThingState.CHAIN1 && frame.VanillaIndex <= (int)ThingState.CHAIN3)
                    offset = frame.VanillaIndex - (int)ThingState.CHAIN1;
            }
            else
            {
                offset = Math.Clamp(entity.PlayerObj.Weapon.FrameState.Frame.Frame, 0, 1);
            }

            entity.PlayerObj.Weapon.SetFlashState(offset);
        }

        WorldStatic.World.FirePlayerHitscanBullets(entity.PlayerObj, 1, Constants.DefaultSpreadAngle, 0,
            entity.PlayerObj.PitchRadians, Constants.EntityShootDistance, WorldStatic.World.Config.Game.AutoAim);
    }

    private static void A_FireCrackle(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "vile/firecrkl", new SoundParams(entity));
        A_Fire(entity);
    }

    private static void A_FireCustomMissile(Entity entity)
    {
        // TODO
    }

    private static void A_FireMissile(Entity entity)
    {
        if (entity.PlayerObj == null || WorldStatic.Rocket == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(1);
        WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PlayerObj.PitchRadians, Constants.EntityShootDistance,
            WorldStatic.World.Config.Game.AutoAim, WorldStatic.Rocket, out _);
    }

    private static void A_FireOldBFG(Entity entity)
    {
        // TODO not sure of difference between A_FireBFG and A_FireOldBFG
        if (entity.PlayerObj == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(40);
        WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PlayerObj.PitchRadians, Constants.EntityShootDistance, false, WorldStatic.BFGBall, out _);
    }

    private static void A_FirePistol(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(1);
        WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/pistol",
            new SoundParams(entity, channel: entity.WeaponSoundChannel,
            context: new SoundContext(SoundEventType.WeaponFired, 0, ushort.MaxValue, 100)));
        entity.PlayerObj.Weapon?.SetFlashState();
        WorldStatic.World.FirePlayerHitscanBullets(entity.PlayerObj, 1, Constants.DefaultSpreadAngle, 0,
            entity.PlayerObj.PitchRadians, Constants.EntityShootDistance, WorldStatic.World.Config.Game.AutoAim);
    }

    private static void A_FirePlasma(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility(1);
        entity.PlayerObj.Weapon?.SetFlashState(WorldStatic.Random.NextByte() & 1);
        WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PlayerObj.PitchRadians, Constants.EntityShootDistance,
            WorldStatic.World.Config.Game.AutoAim, WorldStatic.PlasmaBall, out _);
    }

    private static void A_FireProjectile(Entity entity)
    {
        // TODO
    }

    private static void A_FireSTGrenade(Entity entity)
    {
        // TODO
    }

    private static void A_FireShotgun(Entity entity)
    {
        if (entity.PlayerObj != null)
        {
            entity.PlayerObj.DecreaseAmmoCompatibility(1);
            WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/shotgf",
                new SoundParams(entity, channel: entity.WeaponSoundChannel,
                context: new SoundContext(SoundEventType.WeaponFired, 0, ushort.MaxValue, 100)));
            entity.PlayerObj.Weapon?.SetFlashState();
            WorldStatic.World.FirePlayerHitscanBullets(entity.PlayerObj, Constants.ShotgunBullets, Constants.DefaultSpreadAngle, 0.0,
                entity.PlayerObj.PitchRadians, Constants.EntityShootDistance, WorldStatic.World.Config.Game.AutoAim);
        }
    }

    private static void A_FireShotgun2(Entity entity)
    {
        if (entity.PlayerObj != null)
        {
            entity.PlayerObj.DecreaseAmmoCompatibility(2);
            WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/sshotf",
                new SoundParams(entity, channel: entity.WeaponSoundChannel,
                context: new SoundContext(SoundEventType.WeaponFired, ushort.MaxValue, ushort.MaxValue, 100)));
            entity.PlayerObj.Weapon?.SetFlashState();
            WorldStatic.World.FirePlayerHitscanBullets(entity.PlayerObj, Constants.SuperShotgunBullets, Constants.SuperShotgunSpreadAngle, Constants.SuperShotgunSpreadPitch,
                entity.PlayerObj.PitchRadians, Constants.EntityShootDistance, WorldStatic.World.Config.Game.AutoAim);
        }
    }

    private static void A_FreezeDeath(Entity entity)
    {
        // TODO
    }

    private static void A_FreezeDeathChunks(Entity entity)
    {
        // TODO
    }

    private static void A_GenericFreezeDeath(Entity entity)
    {
        // TODO
    }

    private static void A_GetHurt(Entity entity)
    {
        // TODO
    }

    private static void A_GiveInventory(Entity entity)
    {
        if (!entity.World.GetPickupPlayer(entity, out var player) || entity.FrameState.Frame.Args.Values.Count == 0)
            return;

        int amount = 1;
        if (entity.FrameState.Frame.Args.Values.Count > 1)
            amount = entity.FrameState.Frame.Args.GetInt(1);

        var def = WorldStatic.EntityManager.DefinitionComposer.ResolveInventoryDefinition(entity.FrameState.Frame.Args.GetString(0));
        if (def == null)
            return;

        for (int i = 0; i < amount; i++)
            player.GiveItem(def, null);
    }

    private static void A_GiveToChildren(Entity entity)
    {
        // TODO
    }

    private static void A_GiveToSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_GiveToTarget(Entity entity)
    {
        // TODO
    }

    private static void A_Gravity(Entity entity)
    {
        // TODO
    }

    private static void A_GunFlash(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        var args = GetActionArgs(entity);
        string flashState = args.Count > 0 ? args.GetString(0) : string.Empty;
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        bool noExtChange = (flags & 1) != 0; // GFF_NOEXTCHANGE
        bool isNullFlash = flashState.Equals("Null", StringComparison.OrdinalIgnoreCase);

        // Never pull a dead player out of their Death sequence back into Missile -> Spawn
        // when a lingering weapon/flash overlay calls A_GunFlash on the tick(s) after death.
        if (!noExtChange && !entity.IsDead() && entity.Definition.MissileState != null)
            entity.FrameState.SetFrameIndex(entity, entity.Definition.MissileState.Value);

        if (entity.IsDead() && !isNullFlash)
            return;

        if (flashState.Length > 0)
            entity.PlayerObj.Weapon?.SetFlashState(flashState);
        else
            entity.PlayerObj.Weapon?.SetFlashState();
    }

    private static void A_HeadAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);

        if (entity.InMeleeRange(target))
        {
            int damage = ((WorldStatic.Random.NextByte() % 6) + 1) * 10;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
            entity.PlayAttackSound();
            return;
        }

        if (WorldStatic.CacodemonBall != null)
            FireEnemyProjectile(entity, target, WorldStatic.CacodemonBall);
    }

    private static void A_HideThing(Entity entity)
    {
        // TODO
    }

    private static void A_Hoof(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "cyber/hoof", new SoundParams(entity));
    }

    private static void A_IceGuyDie(Entity entity)
    {
        // TODO
    }

    private static void A_Jump(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIf(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfArmorType(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfCloser(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfHealthLower(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfHigherOrLower(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfInTargetInventory(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfInTargetLOS(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfInventory(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfMasterCloser(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfNoAmmo(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfTargetInLOS(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfTargetInsideMeleeRange(Entity entity)
    {
        // TODO
    }

    private static void A_JumpIfTargetOutsideMeleeRange(Entity entity)
    {
        // TODO
    }

    public static void A_KeenDie(Entity entity)
    {
        A_Fall(entity);

        var world = WorldStatic.World;
        int canonicalDefId = world.ResolveBossReplaceeDefinition(entity.Definition).Id;
        if (!world.AnyBossEntityAlive(canonicalDefId, entity))
        {
            var sectors = world.FindBySectorTag(666);
            foreach (var sector in sectors)
            {
                var special = world.SpecialManager.CreateDoorOpenStaySpecial(sector, VanillaConstants.DoorSlowSpeed * SpecialManager.SpeedFactor);
                world.SpecialManager.AddSpecial(special);
            }
        }
    }

    private static void A_KillChildren(Entity entity)
    {
        // TODO
    }

    private static void A_KillMaster(Entity entity)
    {
        // TODO
    }

    private static void A_KillSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_KillTarget(Entity entity)
    {
        // TODO
    }

    private static void A_KillTracer(Entity entity)
    {
        // TODO
    }

    private static void A_KlaxonBlare(Entity entity)
    {
        // TODO
    }

    private static void A_Light(Entity entity)
    {
        // TODO this is based on decorate parameters
        //if (entity is Player player)
        //    player.ExtraLight = 0;
    }

    private static void A_Light0(Entity entity)
    {
        if (entity.PlayerObj != null)
            entity.PlayerObj.ExtraLight = 0;
    }

    private static void A_Light1(Entity entity)
    {
        if (entity.PlayerObj != null)
            entity.PlayerObj.ExtraLight = 1;
    }

    private static void A_Light2(Entity entity)
    {
        if (entity.PlayerObj != null)
            entity.PlayerObj.ExtraLight = 2;
    }

    private static void A_LightInverse(Entity entity)
    {
        // TODO
    }

    private static void A_LoadShotgun2(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/sshotl", new SoundParams(entity, channel: entity.WeaponSoundChannel));
    }

    private static void A_Log(Entity entity)
    {
        // TODO
    }

    private static void A_LogFloat(Entity entity)
    {
        // TODO
    }

    private static void A_LogInt(Entity entity)
    {
        // TODO
    }

    private static bool CanEnterMonsterCloset(Entity entity) =>
        (entity.ClosetFlags & ClosetFlags.MonsterCloset) != 0 &&
        (entity.Definition.ValidForMonsterCloset ||
         (entity.Definition.ValidForConditionalMonsterCloset &&
          entity.Args.Arg0 == 0 && entity.Args.Arg1 == 0 && entity.Args.Arg2 == 0 && entity.Args.Arg3 == 0 && entity.Args.Arg4 == 0 &&
          (entity.ActorInventory == null || entity.ActorInventory.Count == 0) &&
          (entity.ScriptInventory == null || entity.ScriptInventory.Count == 0)));

    public static void A_Look(Entity entity)
    {
        if (entity.IsDead() && TryFinishCorruptedCorpseDeath(entity))
            return;

        if (CanEnterMonsterCloset(entity))
        {
            entity.SetClosetLook();
            return;
        }

        entity.SetNewTarget(false);
        if (entity.Target() == null && entity.LastFailedSightTargetId < 0)
        {
            entity.LastFailedSightTargetId = 0;
            entity.LastSightResult = false;
        }
    }

    private static void A_Look2(Entity entity)
    {
        // TODO
    }

    private static void A_LookEx(Entity entity)
    {
        // TODO
    }

    private static void A_LoopActiveSound(Entity entity) => ZD_LoopActiveSound(entity);

    private static void A_LowGravity(Entity entity)
    {
        // TODO
    }

    private static void A_M_Saw(Entity entity)
    {
        // TODO
    }

    private static void A_MeleeAttack(Entity entity)
    {
        // TODO
    }

    private static void A_Metal(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "spider/walk", new SoundParams(entity));
    }

    private static void A_MissileAttack(Entity entity)
    {
        // TODO
    }

    private static void A_MonsterRail(Entity entity)
    {
        // TODO
    }

    private static void A_MonsterRefire(Entity entity)
    {
        // TODO
    }

    private static void A_Morph(Entity entity)
    {
        // TODO
    }

    private static void A_NoBlocking(Entity entity)
    {
        entity.Flags.ClearSolid();
        entity.SyncBlockmapPhysicsState();
    }

    private static void A_NoGravity(Entity entity)
    {
        // TODO
    }

    private static void A_OpenShotgun2(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/sshoto", new SoundParams(entity, channel: entity.WeaponSoundChannel));
    }

    private static void A_Overlay(Entity entity)
    {
        // TODO
    }

    private static void A_OverlayAlpha(Entity entity)
    {
        // TODO
    }

    private static void A_OverlayFlags(Entity entity)
    {
        // TODO
    }

    private static void A_OverlayOffset(Entity entity)
    {
        // TODO
    }

    private static void A_OverlayRenderstyle(Entity entity)
    {
        // TODO
    }

    private static void A_PainAttack(Entity entity)
    {
        if (entity.Target() == null)
            return;

        var args = GetActionArgs(entity);
        EntityDefinition? spawnDef = null;
        double addAngle = 0.0;
        int flags = 0;
        int limit = -1;
        if (args.Count > 0)
        {
            string spawnType = args.GetString(0);
            if (!string.IsNullOrEmpty(spawnType))
                spawnDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(spawnType);
            if (args.Count > 1) addAngle = args.EvalDouble(1, entity, 0.0) * DegToRad;
            if (args.Count > 2) flags = args.EvalInt(2, entity, 0);
            if (args.Count > 3) limit = args.EvalInt(3, entity, -1);
        }

        if ((flags & 2) == 0) // !PAF_AIMFACING
            A_FaceTarget(entity);
        A_PainShootSkull(entity, entity.AngleRadians + addAngle, spawnDef, flags, limit);
    }

    private static void A_PainDie(Entity entity)
    {
        var args = GetActionArgs(entity);
        EntityDefinition? spawnDef = args.Count > 0 && !string.IsNullOrEmpty(args.GetString(0))
            ? WorldStatic.EntityManager.DefinitionComposer.GetByName(args.GetString(0))
            : null;
        A_PainShootSkull(entity, entity.AngleRadians + MathHelper.HalfPi, spawnDef);
        A_PainShootSkull(entity, entity.AngleRadians + MathHelper.Pi, spawnDef);
        A_PainShootSkull(entity, entity.AngleRadians + MathHelper.Pi + MathHelper.HalfPi, spawnDef);
    }

    private static void A_PainShootSkull(Entity entity, double angle, EntityDefinition? spawnDef = null, int flags = 0, int limit = -1)
    {
        var skullDef = spawnDef ?? WorldStatic.LostSoul;
        if (skullDef == null)
            return;

        if (limit > 0)
        {
            if (WorldStatic.World.EntityCount(skullDef.Id) >= limit)
                return;
        }
        else if (limit < 0 && spawnDef == null && WorldStatic.World.Config.Compatibility.PainElementalLostSoulLimit.Value.ToBool())
        {
            var def = WorldStatic.EntityManager.DefinitionComposer.GetByName("LostSoul");
            if (def != null && WorldStatic.World.EntityCount(def.Id) > 20)
                return;
        }

        var skullPos = entity.Position;
        skullPos.Z += 8;
        var startPos = skullPos;

        var skull = WorldStatic.EntityManager.Create(skullDef, startPos, 0, 0, 0, default);
        if (skull == null)
            return;

        skull.SetFriendlyFlag(entity.Flags.Friendly());
        double step = 4 + (3 * (entity.Radius + skull.Radius) / 2);
        skullPos += Vec3D.UnitSphere(angle, 0.0) * step;
        startPos += Vec3D.UnitSphere(angle, 0.0) * (entity.Radius + skull.Radius - 2);
        skull.Position = startPos;
        skull.SetCountKillFlag(false);
        skull.Flags.SetIsMonster();

        // Ignore parent for clip checking
        bool wasNoClip = entity.Flags.NoClip();
        entity.Flags.SetNoClip();

        // Add some better checking from the original
        // Set the skull barely clipped into the parent
        // Then check if it can move to it's final position (TryMoveXY does step checking and won't skip lines/entities)
        if (!WorldStatic.World.PhysicsManager.IsPositionValid(skull, startPos.X, startPos.Y) ||
            !WorldStatic.World.PhysicsManager.TryMoveXY(skull, skullPos.X, skullPos.Y).Success)
        {
            skull.Kill(null);
            entity.Flags.SetNoClip(wasNoClip);
            return;
        }

        entity.Flags.SetNoClip(wasNoClip);
        if ((flags & 4) == 0) // !PAF_NOTARGET
            skull.SetTarget(entity.Target());
        if ((flags & 1) == 0) // !PAF_NOSKULLATTACK
            A_SkullAttack(skull);
    }

    private static void A_PlaySoundEx(Entity entity)
    {
        // TODO
    }

    private static void A_PlayWeaponSound(Entity entity)
    {
        // TODO
    }

    private static void A_PlayerSkinCheck(Entity entity)
    {
        // TODO
    }

    private static void A_PosAttack(Entity entity)
    {
        if (entity.Target() == null)
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, "grunt/attack", new(entity));
        A_FaceTarget(entity);

        // could remove GetAutoAimEntity if FireHitscanBullets took optional auto aim angle
        WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, Constants.EntityShootDistance, out double pitch, out _);

        entity.AngleRadians += WorldStatic.Random.NextDiff() * Constants.PosRandomSpread / 255;
        WorldStatic.World.FireHitscan(entity, entity.AngleRadians, pitch, Constants.EntityShootDistance, 3 * ((WorldStatic.Random.NextByte() % 5) + 1));
    }

    private static void A_Print(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string msg = args.GetString(0);
        if (msg.StartsWith('$'))
        {
            string resolved = WorldStatic.World.ArchiveCollection.Language.GetMessage(msg);
            if (!string.IsNullOrEmpty(resolved))
                msg = resolved;
        }
        double time = args.Count > 1 ? args.EvalDouble(1, entity, 3.0) : 3.0;
        string fontName = args.Count > 2 ? args.GetString(2) : string.Empty;
        WorldStatic.World.AcsExecutor.Hud.ShowCenterPrint(msg, fontName, time > 0 ? time : 3.0);
    }

    private static void A_PrintBold(Entity entity) => A_Print(entity);

    private static void A_Punch(Entity entity)
    {
        if (entity.PlayerObj != null)
            PlayerMelee(entity.PlayerObj, 2, 10, 10.0, Constants.EntityMeleeDistance, "player/male/fist");
    }

    private static void A_Quake(Entity entity)
    {
        // TODO
    }

    private static void A_QuakeEx(Entity entity)
    {
        // TODO
    }

    private static void A_QueueCorpse(Entity entity) => WorldStatic.EntityManager.QueueCorpse(entity);

    internal static bool IsQueueCorpseAction(ActionFunction? func) =>
        func == ZD_QueueCorpse || func == A_QueueCorpse;

    internal static bool IsAcsNamedExecuteAction(ActionFunction? func) =>
        func == AcsNamedExecute || func == AcsNamedExecuteAlways || func == AcsNamedExecuteWithResult;

    internal static bool IsExplodeAction(ActionFunction? func) =>
        func == A_Explode || func == A_Detonate || func == A_RadiusDamage;

    internal static bool IsCustomMissileAction(ActionFunction? func) =>
        func == ZD_CustomMissile || func == ZD_SpawnProjectile || func == ZD_ThrowGrenade;

    internal static bool IsChaseOrLookAction(ActionFunction? func) =>
        func == A_Chase || func == ZD_FastChase || func == ZD_ExtChase ||
        func == A_VileChase || func == A_HealChase ||
        func == A_Look || func == ZD_Look2 || func == ZD_LookEx ||
        func == ZD_TurretLook || func == ZD_Wander;

    internal static bool IsRangedSameSpeciesDamageAction(ActionFunction? func) =>
        func == A_PosAttack || func == A_SPosAttack || func == A_SPosAttackUseAtkSound ||
        func == A_CPosAttack || func == ZD_CustomBulletAttack || func == ZD_BasicAttack ||
        func == ZD_WolfAttack || func == ZD_LineAttack || func == ZD_CustomRailgun ||
        func == ZD_RailAttack || func == A_FireRailGun || func == A_MonsterBulletAttack ||
        func == A_Explode || func == A_Detonate || func == A_RadiusDamage ||
        func == A_VileAttack || func == A_SkullAttack || func == A_CyberAttack ||
        func == ZD_DamageTarget || func == ZD_KillTarget;

    internal static bool IsDirectMeleeOrSameSpeciesDamageAction(ActionFunction? func) =>
        IsRangedSameSpeciesDamageAction(func) ||
        func == ZD_CustomMeleeAttack || func == ZD_CustomComboAttack ||
        func == A_SargAttack || func == A_SkelFist || func == A_TroopAttack ||
        func == A_HeadAttack || func == A_BruisAttack || func == A_Scratch ||
        func == A_MonsterMeleeAttack;

    private static void A_RadiusDamageSelf(Entity entity)
    {
        // TODO
    }

    private static void A_RadiusGive(Entity entity)
    {
        // TODO
    }

    private static void A_RadiusThrust(Entity entity)
    {
        // TODO
    }

    private static void A_RailAttack(Entity entity)
    {
        // TODO
    }

    public static bool IsWeaponRaiseOrLower(ActionFunction? fn) => fn == A_Raise || fn == A_Lower;
    public static bool IsWeaponLower(ActionFunction? fn) => fn == A_Lower;

    private static void A_Lower(Entity entity)
    {
        if (entity.PlayerObj == null || entity.PlayerObj.AnimationWeapon == null)
            return;

        double lowerSpeed = Constants.WeaponLowerSpeed;
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            lowerSpeed = args.EvalDouble(0, entity, Constants.WeaponLowerSpeed);

        if ((entity.PlayerObj.ScriptCheatsMask & 1024) != 0)
            entity.PlayerObj.WeaponOffset.Y = Constants.WeaponBottom;
        else
            entity.PlayerObj.WeaponOffset.Y += lowerSpeed;

        if (entity.PlayerObj.WeaponOffset.Y < Constants.WeaponBottom)
            return;

        if (entity.PlayerObj.IsDead())
        {
            entity.PlayerObj.WeaponOffset.Y = Constants.WeaponBottom;
            entity.PlayerObj.AnimationWeapon.FrameState.SetState(entity, entity.Definition, "NULL");
            return;
        }

        entity.PlayerObj.BringupWeapon();
    }

    private static void A_Raise(Entity entity)
    {
        if (entity.PlayerObj == null || entity.PlayerObj.AnimationWeapon == null)
            return;

        double raiseSpeed = Constants.WeaponRaiseSpeed;
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            raiseSpeed = args.EvalDouble(0, entity, Constants.WeaponRaiseSpeed);

        if ((entity.PlayerObj.ScriptCheatsMask & 1024) != 0)
        {
            entity.PlayerObj.SetWeaponUp();
            entity.PlayerObj.ForceWeaponTop();
            entity.PlayerObj.AnimationWeapon.SetReadyState();
            return;
        }

        entity.PlayerObj.WeaponOffset.Y -= raiseSpeed;

        if (entity.PlayerObj.WeaponOffset.Y > Constants.WeaponTop)
            return;

        entity.PlayerObj.SetWeaponUp();
        entity.PlayerObj.WeaponOffset.Y = Constants.WeaponTop;
        entity.PlayerObj.AnimationWeapon.SetReadyState();
    }

    public static void A_WeaponReady(Entity entity)
    {
        var args = GetActionArgs(entity);
        int wrfFlags = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        A_WeaponReady(entity, wrfFlags);
    }

    public static void A_WeaponReady(Entity entity, int wrfFlags)
    {
        if (entity.PlayerObj == null || entity.PlayerObj.Weapon == null)
            return;

        var player = entity.PlayerObj;
        player.Weapon.ReadyState = true;
        player.WeaponOffset.Y = Constants.WeaponTop;
        player.WeaponOffset.X = player.DefaultWeaponOffsetX;

        bool playReadySound;
        // If using dehacked then use hard-coded vanilla frame index check
        if (WorldStatic.Dehacked)
            playReadySound = player.Weapon.FrameState.Frame.VanillaIndex == (int)ThingState.SAW;
        else
            playReadySound = player.Weapon.FrameState.IsState(player.Weapon.Definition, Constants.FrameStates.Ready);

        if (!player.IsVooDooDoll && player.Weapon.Definition.Properties.Weapons.ReadySound.Length > 0 && playReadySound)
        {
            WorldStatic.SoundManager.CreateSoundOn(entity, player.Weapon.Definition.Properties.Weapons.ReadySound,
                new SoundParams(entity, channel: entity.WeaponSoundChannel));
        }

        bool noBob = (wrfFlags & 1) != 0;            // WRF_NOBOB
        bool noSwitch = (wrfFlags & 2) != 0;         // WRF_NOSWITCH
        bool noPrimary = (wrfFlags & 4) != 0;        // WRF_NOPRIMARY
        bool noSecondary = (wrfFlags & 8) != 0;      // WRF_NOSECONDARY
        bool allowReload = (wrfFlags & 16) != 0;     // WRF_ALLOWRELOAD
        bool allowZoom = (wrfFlags & 32) != 0;       // WRF_ALLOWZOOM
        bool disableSwitch = (wrfFlags & 64) != 0;   // WRF_DISABLESWITCH
        bool allowUser1 = (wrfFlags & 128) != 0;     // WRF_ALLOWUSER1
        bool allowUser2 = (wrfFlags & 256) != 0;     // WRF_ALLOWUSER2
        bool allowUser3 = (wrfFlags & 512) != 0;     // WRF_ALLOWUSER3
        bool allowUser4 = (wrfFlags & 1024) != 0;    // WRF_ALLOWUSER4

        player.WeaponNoBob = noBob;
        player.WeaponDisableSwitch = disableSwitch;

        if (player.IsDead())
        {
            player.LowerWeapon();
            return;
        }

        if (!noSwitch && !disableSwitch && entity.PlayerObj.PendingWeapon != null)
        {
            entity.PlayerObj.LowerWeapon();
            return;
        }
        if (!noPrimary && !noSecondary)
            player.Weapon.IsAltFire = false;
        bool noAutoFire = player.Weapon.Definition.Flags.WeaponNoAutofire();
        if (!noPrimary && (!noAutoFire || !player.AttackDown))
            player.Weapon.ReadyToFire = true;
        if (!noSecondary && player.Weapon.HasAltFire && (!noAutoFire || !player.AltAttackDown))
            player.Weapon.ReadyToAltFire = true;

        // Check Reload / Zoom / User1..4 weapon buttons (ZDoom BT_RELOAD=0x40, BT_ZOOM=0x80, BT_USER1..4=0x200000..0x1000000).
        // Defer state transitions to the end of Weapon.Tick() (matching GZDoom's P_MovePsprites and Helion's
        // RequestFire/RequestAltFire pattern) so a 0-tic bounce back to Ready (such as reloading with empty
        // reserve ammo) runs once per tic instead of recursing infinitely inside FrameState.SetFrameIndex.
        int btns = player.ScriptButtons | player.ScriptUserButtons | player.PendingScriptUserButtons;
        if (allowReload && (btns & 0x40) != 0 && TryRequestWeaponActionState(player.Weapon, "Reload"))
            return;
        if (allowZoom && (btns & 0x80) != 0 && TryRequestWeaponActionState(player.Weapon, "Zoom"))
            return;
        if (allowUser1 && (btns & 0x200000) != 0 && TryRequestWeaponActionState(player.Weapon, "User1"))
            return;
        if (allowUser2 && (btns & 0x400000) != 0 && TryRequestWeaponActionState(player.Weapon, "User2"))
            return;
        if (allowUser3 && (btns & 0x800000) != 0 && TryRequestWeaponActionState(player.Weapon, "User3"))
            return;
        if (allowUser4 && (btns & 0x1000000) != 0 && TryRequestWeaponActionState(player.Weapon, "User4"))
            return;

        bool primaryHeld = player.TickCommand.Has(TickCommands.Attack);
        bool altHeld = player.TickCommand.Has(TickCommands.AltAttack);
        bool fired = false;

        if (primaryHeld)
        {
            if (!noPrimary)
                fired = player.FireWeapon();
            player.AttackDown = true;
        }
        else
        {
            player.AttackDown = false;
        }

        if (altHeld)
        {
            if (!fired && !noSecondary)
                fired = player.FireAltWeapon();
            player.AltAttackDown = true;
        }
        else
        {
            player.AltAttackDown = false;
        }

        if (!primaryHeld && !altHeld)
            player.Refire = false;
    }

    private static void A_RaiseChildren(Entity entity)
    {
        // TODO
    }

    private static void A_RaiseMaster(Entity entity)
    {
        // TODO
    }

    private static void A_RaiseSelf(Entity entity)
    {
        // TODO
    }

    private static void A_RaiseSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_ReFire(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        var player = entity.PlayerObj;
        if (player.PendingWeapon != null)
        {
            player.Refire = false;
            return;
        }

        var weapon = player.Weapon;
        bool isAlt = weapon?.IsAltFire == true;
        bool canRefire = isAlt ? player.CanAltFireWeapon() : player.CanFireWeapon();

        if (canRefire)
        {
            player.Refire = true;
            if (weapon != null)
            {
                var args = GetActionArgs(entity);
                string targetState = args.Count > 0 ? args.GetString(0) : string.Empty;
                if (targetState.Length > 0 && weapon.Definition.States.Labels.ContainsKey(targetState))
                {
                    weapon.FrameState.SetState(entity, weapon.Definition, targetState);
                }
                else if (isAlt)
                {
                    if (weapon.Definition.States.Labels.ContainsKey(Constants.FrameStates.AltHold))
                        weapon.FrameState.SetState(entity, weapon.Definition, Constants.FrameStates.AltHold);
                    else
                        weapon.SetAltFireState();
                }
                else if (weapon.Definition.States.Labels.ContainsKey(Constants.FrameStates.Hold))
                {
                    weapon.FrameState.SetState(entity, weapon.Definition, Constants.FrameStates.Hold);
                }
                else
                {
                    weapon.SetFireState();
                }
            }
            player.SetFireState();

            if (weapon != null && !weapon.Definition.Flags.WeaponNoAlert())
                WorldStatic.World.NoiseAlert(entity, entity);
        }
        else
        {
            if (!isAlt && !player.CheckAmmo())
                player.TrySwitchWeapon();
            else if (isAlt && !player.CheckAltAmmo() && !player.CheckAmmo())
                player.TrySwitchWeapon();
            player.Refire = false;
        }
    }

    private static void A_RearrangePointers(Entity entity)
    {
        // TODO
    }

    private static void A_Recoil(Entity entity)
    {
        // TODO
    }

    private static void A_Remove(Entity entity)
    {
        // TODO
    }

    private static void A_RemoveChildren(Entity entity)
    {
        // TODO
    }

    private static void A_RemoveMaster(Entity entity)
    {
        // TODO
    }

    private static void A_RemoveSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_RemoveTarget(Entity entity)
    {
        // TODO
    }

    private static void A_RemoveTracer(Entity entity)
    {
        // TODO
    }

    private static void A_ResetHealth(Entity entity)
    {
        // TODO
    }

    private static void A_ResetReloadCounter(Entity entity)
    {
        // TODO
    }

    private static void A_Respawn(Entity entity)
    {
        // TODO
    }

    private static void A_SPosAttack(Entity entity)
    {
        if (entity.Target() == null)
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, "shotguy/attack", new(entity));
        A_FaceTarget(entity);

        // could remove GetAutoAimEntity if FireHitscanBullets took optional auto aim angle
        WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, Constants.EntityShootDistance, out double pitch, out _);

        double angle = entity.AngleRadians;
        for (int i = 0; i < 3; i++)
            WorldStatic.World.FireHitscan(entity, angle + (WorldStatic.Random.NextDiff() * Constants.PosRandomSpread / 255),
                pitch, Constants.EntityShootDistance, 3 * ((WorldStatic.Random.NextByte() % 5) + 1));
    }

    public static void A_SargAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        if (entity.InMeleeRange(target))
        {
            int damage = ((WorldStatic.Random.NextByte() % 10) + 1) * 4;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
        }
    }

    private static string NormalizeOptionalSound(string sound)
    {
        if (string.IsNullOrEmpty(sound) || sound.Equals("none", StringComparison.OrdinalIgnoreCase) || sound == "0")
            return string.Empty;
        return sound;
    }

    private static void A_Saw(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        var args = GetActionArgs(entity);
        string fullSound = args.Count > 0 ? NormalizeOptionalSound(args.GetString(0)) : "weapons/sawfull";
        string hitSound = args.Count > 1 ? NormalizeOptionalSound(args.GetString(1)) : "weapons/sawhit";
        int baseDamage = args.Count > 2 ? args.EvalInt(2, entity, 2) : 2;
        string puffName = args.Count > 3 ? args.GetString(3) : string.Empty;
        int sfFlags = args.Count > 4 ? args.EvalInt(4, entity, 0) : 0;
        double range = args.Count > 5 && args.EvalDouble(5, entity, 0.0) > 0
            ? args.EvalDouble(5, entity, Constants.EntityMeleeDistance + 1)
            : Constants.EntityMeleeDistance + 1;
        double lifesteal = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;
        int lifestealMax = args.Count > 9 ? args.EvalInt(9, entity, 0) : 0;

        bool noRandom = (sfFlags & 1) != 0; // SF_NORANDOM
        int damage = noRandom ? Math.Max(1, baseDamage) : baseDamage * ((WorldStatic.Random.NextByte() % 10) + 1);
        double angle = player.AngleRadians + (WorldStatic.Random.NextDiff() * Constants.MeleeAngle / 255);
        double pitch = player.PitchRadians;
        if (WorldStatic.World.Config.Game.AutoAim && WorldStatic.World.GetAutoAimEntity(entity, player.HitscanAttackPos, player.AngleRadians, range, out var autoAimPitch, out _))
            pitch = autoAimPitch;

        // Doom added + 1 so the bulletpuff would include the spark state
        Entity? hitEntity = WorldStatic.World.FireHitscan(entity, angle, pitch, range, damage, customPuff: ResolveOptionalPuff(puffName));
        if (hitEntity == null)
        {
            if (!string.IsNullOrEmpty(fullSound))
            {
                WorldStatic.SoundManager.CreateSoundOn(entity, fullSound,
                    new SoundParams(entity, channel: entity.WeaponSoundChannel,
                    context: new SoundContext(SoundEventType.WeaponFired, 0, ushort.MaxValue, 100)));
            }
        }
        else
        {
            if (!string.IsNullOrEmpty(hitSound))
            {
                WorldStatic.SoundManager.CreateSoundOn(entity, hitSound,
                    new SoundParams(entity, channel: entity.WeaponSoundChannel,
                    context: new SoundContext(SoundEventType.MeleeWeaponHit, 0, ushort.MaxValue, 100)));
            }
            if (lifesteal > 0)
            {
                int heal = Math.Max(1, (int)(damage * lifesteal));
                int maxHp = lifestealMax > 0 ? lifestealMax : player.GetEffectiveMaxHealth();
                if (player.Health < maxHp)
                    player.Health = Math.Min(maxHp, player.Health + heal);
            }
            double toAngle = MathHelper.GetPositiveAngle(entity.Position.Angle(hitEntity.Position));
            double playerAngle = MathHelper.GetPositiveAngle(player.AngleRadians);
            const double AngleLarger = MathHelper.HalfPi / 20;
            const double AngleSmaller = MathHelper.HalfPi / 21;
            if (MathHelper.GetNormalAngle(toAngle - playerAngle) < 0)
            {
                if (MathHelper.GetNormalAngle(toAngle - playerAngle) < -AngleLarger)
                    playerAngle = toAngle + AngleSmaller;
                else
                    playerAngle -= AngleLarger;
            }
            else
            {
                if (MathHelper.GetNormalAngle(toAngle - playerAngle) > AngleLarger)
                    playerAngle = toAngle - AngleSmaller;
                else
                    playerAngle += AngleLarger;
            }

            // Doom used this to move the player forward in the tick function.
            player.Flags.SetJustAttacked();
            player.AngleRadians = playerAngle;
        }
    }

    private static void A_ScaleVelocity(Entity entity)
    {
        // TODO
    }

    private static void A_Pain(Entity entity)
    {
        if (entity.Definition.Properties.PainSound.Length == 0)
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, entity.Definition.Properties.PainSound,
            new SoundParams(entity, type: SoundType.Pain));
    }

    private static void A_PlayerScream(Entity entity)
    {
        if (!entity.IsPlayer || entity.Definition.Properties.DeathSound.Length > 0)
        {
            A_Scream(entity);
            return;
        }

        string deathSound = entity.Health > -50 ? "*death" : "*xdeath";
        WorldStatic.SoundManager.CreateSoundOn(entity, deathSound, new SoundParams(entity));
    }

    private static void A_Scream(Entity entity)
    {
        entity.PlayDeathSound();
    }

    private static void A_XScream(Entity entity)
    {
        if (entity.IsPlayer)
            WorldStatic.SoundManager.CreateSoundOn(entity, "*gibbed", new SoundParams(entity));
        else
            WorldStatic.SoundManager.CreateSoundOn(entity, "misc/gibbed", new SoundParams(entity));

    }

    private static void A_ScreamAndUnblock(Entity entity)
    {
        // TODO
    }

    private static void A_SeekerMissile(Entity entity)
    {
        // TODO
    }

    private static void A_SelectWeapon(Entity entity)
    {
        if (!entity.World.GetPickupPlayer(entity, out var player) || entity.FrameState.Frame.Args.Values.Count == 0)
            return;

        var weapon = player.Inventory.Weapons.GetWeapon(entity.FrameState.Frame.Args.GetString(0));
        if (weapon == null)
            return;

        player.ChangeWeapon(weapon);
    }

    private static void A_SentinelBob(Entity entity)
    {
        // TODO
    }

    private static void A_SentinelRefire(Entity entity)
    {
        // TODO
    }

    private static void A_SetAngle(Entity entity)
    {
        // TODO
    }

    private static void A_SetArg(Entity entity)
    {
        // TODO
    }

    private static void A_SetBlend(Entity entity)
    {
        // TODO
    }

    private static void A_SetChaseThreshold(Entity entity)
    {
        // TODO
    }

    private static void A_SetCrosshair(Entity entity)
    {
        // TODO
    }

    private static void A_SetDamageType(Entity entity)
    {
        // TODO
    }

    private static void A_SetFloat(Entity entity)
    {
        // TODO
    }

    private static void A_SetFloatBobPhase(Entity entity)
    {
        // TODO
    }

    private static void A_SetFloatSpeed(Entity entity)
    {
        // TODO
    }

    private static void A_SetFloorClip(Entity entity)
    {
        // TODO
    }

    private static void A_SetGravity(Entity entity)
    {
        // TODO
    }

    private static void A_SetHealth(Entity entity)
    {
        // TODO
    }

    private static void A_SetInventory(Entity entity)
    {
        // TODO
    }

    private static void A_SetInvulnerable(Entity entity)
    {
        // TODO
    }

    private static void A_SetMass(Entity entity)
    {
        // TODO
    }

    private static void A_SetMugshotState(Entity entity)
    {
        // TODO
    }

    private static void A_SetPainThreshold(Entity entity)
    {
        // TODO
    }

    private static void A_SetPitch(Entity entity)
    {
        // TODO
    }

    private static void A_SetReflective(Entity entity)
    {
        // TODO
    }

    private static void A_SetReflectiveInvulnerable(Entity entity)
    {
        // TODO
    }

    private static void A_SetRenderStyle(Entity entity)
    {
        // TODO
    }

    private static void A_SetRipMax(Entity entity)
    {
        // TODO
    }

    private static void A_SetRipMin(Entity entity)
    {
        // TODO
    }

    private static void A_SetRipperLevel(Entity entity)
    {
        // TODO
    }

    private static void A_SetRoll(Entity entity)
    {
        // TODO
    }

    private static void A_SetScale(Entity entity)
    {
        // TODO
    }

    private static void A_SetShadow(Entity entity)
    {
        // TODO
    }

    private static void A_SetShootable(Entity entity)
    {
        // TODO
    }

    private static void A_SetSize(Entity entity)
    {
        // TODO
    }

    private static void A_SetSolid(Entity entity)
    {
        // TODO
    }

    private static void A_SetSpecial(Entity entity)
    {
        // TODO
    }

    private static void A_SetSpecies(Entity entity)
    {
        // TODO
    }

    private static void A_SetSpeed(Entity entity)
    {
        // TODO
    }

    private static void A_SetSpriteAngle(Entity entity)
    {
        // TODO
    }

    private static void A_SetSpriteRotation(Entity entity)
    {
        // TODO
    }

    private static void A_SetTeleFog(Entity entity)
    {
        // TODO
    }

    private static void A_SetTics(Entity entity)
    {
        // TODO
    }

    private static void A_SetTranslation(Entity entity)
    {
        // TODO
    }

    private static void A_SetTranslucent(Entity entity)
    {
        // TODO
    }

    private static void A_SetUserArray(Entity entity)
    {
        // TODO
    }

    private static void A_SetUserArrayFloat(Entity entity)
    {
        // TODO
    }

    private static void A_SetUserVar(Entity entity)
    {
        // TODO
    }

    private static void A_SetUserVarFloat(Entity entity)
    {
        // TODO
    }

    private static void A_SetVisibleRotation(Entity entity)
    {
        // TODO
    }

    private static void A_SkelFist(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);

        if (entity.InMeleeRange(target))
        {
            int damage = ((WorldStatic.Random.NextByte() % 10) + 1) * 6;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
            WorldStatic.SoundManager.CreateSoundOn(entity, "skeleton/melee", new SoundParams(entity));
        }
    }

    public static void A_SkelMissile(Entity entity)
    {
        var target = entity.Target();
        if (target == null || WorldStatic.RevenantTracer == null)
            return;

        A_FaceTarget(entity);
        var fireball = FireEnemyProjectile(entity, target, WorldStatic.RevenantTracer, zOffset: 16);
        fireball?.SetTracer(target);
    }

    private static void A_SkelWhoosh(Entity entity)
    {
        if (entity.Target() == null)
            return;

        A_FaceTarget(entity);
        WorldStatic.SoundManager.CreateSoundOn(entity, "skeleton/swing", new SoundParams(entity));
    }

    public static void A_SkullAttack(Entity entity)
    {
        if (entity.IsDead() && TryFinishCorruptedCorpseDeath(entity))
            return;

        var target = entity.Target();
        if (target == null)
            return;

        entity.PlayAttackSound();
        A_FaceTarget(entity);

        var args = GetActionArgs(entity);
        double speed = args.Count > 0 ? args.EvalDouble(0, entity, 20.0) : 20.0;
        if (speed <= 0.0)
            speed = 20.0;

        var targetCenter = target.CenterPoint;
        entity.Velocity = Vec3D.UnitSphere(entity.AngleRadians,
            entity.Position.Pitch(targetCenter, targetCenter.XY.Distance(entity.Position.XY))) * speed;
        entity.Flags.SetSkullfly();
    }

    private static void A_SkullPop(Entity entity)
    {
        // TODO
    }

    private static void A_SoundPitch(Entity entity)
    {
        // TODO
    }

    private static void A_SoundVolume(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnDebris(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnItem(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnItemEx(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnParticle(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnProjectile(Entity entity)
    {
        // TODO
    }

    private static void A_SpawnSound(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "brain/cube", new SoundParams(entity, false, Attenuation.Default));
        A_SpawnFly(entity);
    }

    private static void A_SpidRefire(Entity entity)
    {
        Refire(entity, 10);
    }

    private static void Refire(Entity entity, int randomChance)
    {
        var target = entity.Target();
        A_FaceTarget(entity);

        if (WorldStatic.Random.NextByte() < randomChance)
            return;

        if (target == null || target.IsDead() ||
            !WorldStatic.World.CheckLineOfSight(entity, target))
        {
            entity.SetSeeState();
        }
    }

    private static void A_SPosAttackUseAtkSound(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        entity.PlayAttackSound();
        A_FaceTarget(entity);

        // could remove GetAutoAimEntity if FireHitscanBullets took optional auto aim angle
        WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, Constants.EntityShootDistance, out double pitch, out _);

        for (int i = 0; i < 3; i++)
        {
            double angle = entity.AngleRadians + WorldStatic.Random.NextDiff() * Constants.PosRandomSpread / 255;
            WorldStatic.World.FireHitscan(entity, angle, pitch, Constants.EntityShootDistance, 3 * ((WorldStatic.Random.NextByte() % 5) + 1));
        }
    }

    private static void A_SprayDecal(Entity entity)
    {
        // TODO
    }

    private static void A_StartFire(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "vile/firestrt", new SoundParams(entity));
    }

    private static void A_Stop(Entity entity)
    {
        entity.Velocity.X = 0;
        entity.Velocity.Y = 0;
        entity.Velocity.Z = 0;
    }

    private static void A_StopSound(Entity entity)
    {
        // TODO
    }

    private static void A_StopSoundEx(Entity entity)
    {
        // TODO
    }

    private static void A_SwapTeleFog(Entity entity)
    {
        // TODO
    }

    private static void A_TakeFromChildren(Entity entity)
    {
        // TODO
    }

    private static void A_TakeFromSiblings(Entity entity)
    {
        // TODO
    }

    private static void A_TakeFromTarget(Entity entity)
    {
        // TODO
    }

    private static void A_TakeInventory(Entity entity)
    {
        // TODO
    }

    private static void A_Teleport(Entity entity)
    {
        // TODO
    }

    private static void A_ThrowGrenade(Entity entity)
    {
        // TODO
    }

    private static void A_TossGib(Entity entity)
    {
        // TODO
    }

    public static void A_Tracer(Entity entity)
    {
        if ((WorldStatic.World.Gametick & 3) != 0)
            return;

        SpawnTracerPuff(entity);
        WorldStatic.World.TracerSeek(entity, Math.PI, Constants.TracerAngle, SetTracerAngleDoom, DoomTracerVelocity);
    }

    private static void SpawnTracerPuff(Entity entity)
    {
        WorldStatic.EntityManager.Create(WorldStatic.RevenantTracerSmoke, entity.Position, 0, 0, 0, default);

        var puff = WorldStatic.EntityManager.Create(WorldStatic.BulletPuff, entity.Position, 0, 0, 0, default);
        if (puff != null)
        {
            puff.Position.Z = entity.Position.Z + (WorldStatic.Random.NextDiff() * Constants.PuffRandZ);
            puff.SetRandomizeTicks();
            puff.Velocity.Z = 1;
        }
    }

    private static double DoomTracerVelocity(Entity tracer, Entity target)
    {
        double distance = tracer.Position.ApproximateDistance2D(target.Position);
        double z = target.Position.Z - tracer.Position.Z + 40;
        double slope = GetTracerSlope(z, distance, tracer.Definition.Properties.MissileMovementSpeed);

        if (slope < tracer.Velocity.Z)
            return tracer.Velocity.Z - 0.125;

        return tracer.Velocity.Z + 0.125;
    }

    private static void A_Tracer2(Entity entity)
    {
        // TODO
    }

    private static void A_TransferPointer(Entity entity)
    {
        // TODO
    }

    public static void A_TroopAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);

        if (entity.InMeleeRange(target))
        {
            int damage = ((WorldStatic.EntityManager.World.Random.NextByte() % 8) + 1) * 3;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
            WorldStatic.SoundManager.CreateSoundOn(entity, "imp/melee", new SoundParams(entity));
            return;
        }

        if (WorldStatic.DoomImpBall != null)
            FireEnemyProjectile(entity, target, WorldStatic.DoomImpBall);
    }

    private static void A_TurretLook(Entity entity)
    {
        // TODO
    }

    private static void A_UnHideThing(Entity entity)
    {
        // TODO
    }

    private static void A_UnSetFloorClip(Entity entity)
    {
        // TODO
    }

    private static void A_UnSetInvulnerable(Entity entity)
    {
        // TODO
    }

    private static void A_UnSetReflective(Entity entity)
    {
        // TODO
    }

    private static void A_UnSetReflectiveInvulnerable(Entity entity)
    {
        // TODO
    }

    private static void A_UnSetShootable(Entity entity)
    {
        // TODO
    }

    private static void A_UnsetFloat(Entity entity)
    {
        // TODO
    }

    private static void A_UnsetSolid(Entity entity)
    {
        // TODO
    }

    private static void A_VileAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);

        if (!WorldStatic.World.CheckLineOfSight(entity, target))
            return;

        var args = GetActionArgs(entity);
        string sound = args.Count > 0 && !string.IsNullOrEmpty(args.GetString(0)) ? args.GetString(0) : "vile/stop";
        int initialDmg = args.Count > 1 ? args.EvalInt(1, entity, 20) : 20;
        int blastDmg = args.Count > 2 ? args.EvalInt(2, entity, 70) : 70;
        int blastRadius = args.Count > 3 ? args.EvalInt(3, entity, 70) : 70;
        double thrust = args.Count > 4 ? args.EvalDouble(4, entity, 1.0) : 1.0;
        string? dmgType = args.Count > 5 && !string.IsNullOrEmpty(args.GetString(5)) ? args.GetString(5) : null;
        if (dmgType != null && dmgType.Equals("none", StringComparison.OrdinalIgnoreCase))
            dmgType = null;
        int flags = args.Count > 6 ? args.EvalInt(6, entity, 0) : 0;
        string? directDmgType = (flags & 1) != 0 ? dmgType : null; // VAF_DMGTYPEAPPLYTODIRECT

        WorldStatic.SoundManager.CreateSoundOn(entity, sound, new SoundParams(entity));
        if (initialDmg > 0)
            WorldStatic.World.DamageEntity(target, entity, initialDmg, DamageType.Normal, Thrust.Horizontal, customDamageType: directDmgType);
        target.Velocity.Z = (1000.0 * thrust) / Math.Max(1, target.EffectiveMass);

        var fire = entity.Tracer();
        if (fire == null)
            return;

        Vec2D newPos = target.Position.XY - (Vec2D.UnitCircle(entity.AngleRadians) * 24);
        fire.Position = newPos.To3D(target.Position.Z);
        bool useZDoomFalloff = args.Count > 0 && blastDmg != blastRadius;
        WorldStatic.World.RadiusExplosion(fire, entity, blastRadius, blastDmg, zdoomFalloff: useZDoomFalloff, customDamageType: dmgType);
    }

    public static void A_VileChase(Entity entity)
    {
        // Doom just used VILE_HEAL1 state. With dehacked this means you can give a random thing A_VileChase and it will use this state.
        EntityFrame? healState;
        if (entity.Definition.HealFrame != null)
            healState = entity.Definition.HealFrame;
        else
            healState = WorldStatic.World.ArchiveCollection.EntityFrameTable.GetVileHealFrame();

        if (healState == null)
        {
            A_Chase(entity);
            return;
        }

        if (!WorldStatic.World.HealChase(entity, healState, "vile/raise"))
            A_Chase(entity);
    }

    private static void A_VileStart(Entity entity)
    {
        WorldStatic.SoundManager.CreateSoundOn(entity, "vile/start", new SoundParams(entity));
    }

    private static void A_VileTarget(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        var fire = WorldStatic.EntityManager.Create(WorldStatic.ArchvileFire, target.Position, 0, 0, 0, default);
        if (fire != null)
        {
            fire.SetOwner(entity);
            entity.SetTracer(fire);
            fire.SetTarget(entity);
            fire.SetTracer(target);
            A_Fire(fire);
        }
    }

    public static void A_Wander(Entity entity, int flags = 0)
    {
        if (entity.IsFrozen() || entity.Flags.Dormant())
            return;

        bool allowDirectionTurn = (flags & (ChfNoDirectionTurn | ChfDontTurn)) == 0;
        if (entity.SlowTickMultiplier <= 1 && allowDirectionTurn)
            entity.TurnTowardsMovementDirection();

        if ((flags & ChfDontMove) != 0)
            return;

        if (--entity.MoveCount < 0 || !entity.MoveEnemy(out _))
        {
            entity.SetMoveDirection((Entity.MoveDir)(WorldStatic.Random.NextByte() & 7));
            entity.MoveCount = WorldStatic.Random.NextByte() & 15;
            if (entity.SlowTickMultiplier > 1 && allowDirectionTurn)
                entity.SetToMovementDirection();
        }
    }

    private static void A_Warp(Entity entity)
    {
        // TODO
    }

    private static void A_WeaponOffset(Entity entity)
    {
        // TODO
    }

    private static void A_Weave(Entity entity)
    {
        // TODO
    }

    private static void A_WolfAttack(Entity entity)
    {
        // TODO
    }

    private static void A_ZoomFactor(Entity entity)
    {
        // TODO
    }

    private static void HealThing(Entity entity)
    {
        Entity target = entity.World.GetPickupPlayer(entity, out var player) ? player : entity;
        var args = GetActionArgs(entity);
        int healAmount = args.GetInt(0);
        if (healAmount <= 0)
            return;

        int max = args.Count > 1 ? args.GetInt(1) : 0;
        if (max <= 0)
        {
            max = target.PlayerObj != null
                ? target.PlayerObj.GetEffectiveMaxHealth()
                : (target.ScriptSpawnHealthOverride > 0 ? target.ScriptSpawnHealthOverride : target.Properties.Health);
        }
        else if (max == 1 && target.IsPlayer)
        {
            max = WorldStatic.MaxSoulsphere + (target.PlayerObj?.GetHealthStaminaBonus() ?? 0);
        }

        target.AddHealth(healAmount, max);
    }

    private static void A_Die(Entity entity)
    {
        entity.Kill(null);
    }

    private static void A_RandomJump(Entity entity)
    {
        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (WorldStatic.World.Random.NextByte() < entity.FrameState.Frame.DehackedMisc2 &&
            entityFrameTable.VanillaFrameMap.TryGetValue(entity.FrameState.Frame.DehackedMisc1, out EntityFrame? newFrame))
        {
            entity.FrameState.SetState(entity, newFrame);
        }
    }

    private static void A_PlaySound(Entity entity)
    {
        int soundIndex = entity.FrameState.Frame.DehackedMisc1;

        Attenuation attenuation = entity.FrameState.Frame.DehackedMisc2 > 0 ? Attenuation.None : Attenuation.Default;
        PlayDehackedSound(entity, soundIndex, attenuation, SoundChannel.Default);
    }

    private static void A_Detonate(Entity entity)
    {
        WorldStatic.World.RadiusExplosion(entity, entity.Target() ?? entity, entity.Properties.Damage.Value, entity.Properties.Damage.Value);
    }

    private static void A_Spawn(Entity entity)
    {
        if (!GetDehackedActorDefinition(entity.FrameState.Frame.DehackedMisc1, out var def))
            return;

        Vec3D pos = entity.Position;
        pos.Z += entity.FrameState.Frame.DehackedMisc2;
        var spawnEntity = WorldStatic.EntityManager.Create(def, pos, 0, 0, 0, default);
        if (spawnEntity == null)
            return;

        spawnEntity.SetFriendlyFlag(entity.Flags.Friendly());
    }

    private static void A_Face(Entity entity)
    {
        entity.AngleRadians = MathHelper.ToRadians(entity.FrameState.Frame.DehackedMisc1);
    }

    private static void A_Turn(Entity entity)
    {
        entity.AngleRadians += MathHelper.ToRadians(entity.FrameState.Frame.DehackedMisc1);
    }

    private static void A_Scratch(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        A_FaceTarget(entity);
        if (entity.InMeleeRange(target))
        {
            PlayDehackedSound(entity, entity.FrameState.Frame.DehackedMisc2, Attenuation.Default, SoundChannel.Default);
            WorldStatic.World.DamageEntity(target, entity, entity.FrameState.Frame.DehackedMisc1, DamageType.AlwaysApply, Thrust.Horizontal);
        }
    }

    // A_Mushroom from WinMBF.
    // Credit to Lee Killough et al.
    private static void A_Mushroom(Entity entity)
    {
        var args = GetActionArgs(entity);
        EntityDefinition? spawnDef = args.Count > 0 && !string.IsNullOrEmpty(args.GetString(0))
            ? WorldStatic.EntityManager.DefinitionComposer.GetByName(args.GetString(0))
            : WorldStatic.FatShot;
        int count = args.Count > 1 && args.EvalInt(1, entity, 0) > 0
            ? args.EvalInt(1, entity, entity.Properties.Damage.Value)
            : entity.Properties.Damage.Value;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        double misc1 = args.Count > 3 && args.EvalDouble(3, entity, 0.0) > 0
            ? args.EvalDouble(3, entity, 4.0)
            : (entity.FrameState.Frame.DehackedMisc1 > 0 ? MathHelper.FromFixed(entity.FrameState.Frame.DehackedMisc1) : 4);
        double misc2 = args.Count > 4 && args.EvalDouble(4, entity, 0.0) > 0
            ? args.EvalDouble(4, entity, 0.5)
            : (entity.FrameState.Frame.DehackedMisc2 > 0 ? MathHelper.FromFixed(entity.FrameState.Frame.DehackedMisc2) : 0.5);

        Vec3D velocity = new(misc2, misc2, misc2);
        Vec3D oldPos = entity.Position;
        double oldAngle = entity.AngleRadians;

        if ((flags & 2) == 0) // !MSF_DONTHURT
            ExplodeDefault(entity);

        if (spawnDef != null)
        {
            for (int i = -count; i <= count; i += 8)
            {
                for (int j = -count; j <= count; j += 8)
                {
                    Vec3D firePos = entity.Position;
                    firePos.X += i;
                    firePos.Y += j;
                    firePos.Z += MathHelper.ApproximateDistance(i, j) * misc1;

                    entity.AngleRadians = entity.Position.Angle(firePos);
                    Entity? projectile = WorldStatic.World.FireProjectile(entity, entity.AngleRadians, 0, 0, false, spawnDef, out _);
                    if (projectile != null)
                    {
                        // Need to use fixed point calculations to get this right
                        int dist = MathHelper.ToFixed(entity.Position.ApproximateDistance2D(firePos));
                        dist /= Math.Max(1, MathHelper.ToFixed(projectile.Definition.Properties.MissileMovementSpeed));
                        dist = Math.Clamp(dist, 1, int.MaxValue);
                        projectile.Velocity.Z = MathHelper.FromFixed(MathHelper.ToFixed(firePos.Z - entity.Position.Z) / dist);
                        projectile.Velocity *= velocity;
                        projectile.Flags.ClearNoGravity();
                    }
                }
            }
        }

        entity.Position = oldPos;
        entity.AngleRadians = oldAngle;
    }

    private static Line? DummyLine;
    private static LineSpecial DummyLineSpecial = new(ZDoomLineSpecialType.None);
    private static Sector DummySector = Sector.CreateDefault();

    public static void A_LineEffect(Entity entity)
    {
        SpecialArgs specialArgs = new();
        if (!CreateLineEffectSpecial(entity.FrameState.Frame, DummyLineSpecial, out var flags, ref specialArgs))
            return;

        // MBF used the first line in the map - this is a little too janky so instead create a dummy inaccessible one...
        // Because the same line was reused single activations will be broken with further calls of A_LineEffect
        DummyLine ??= SpecialManager.CreateDummyLine(flags, DummyLineSpecial, specialArgs, DummySector);

        DummyLine.Special = DummyLineSpecial;
        DummyLine.Args = specialArgs;
        DummyLine.Flags = flags;

        EntityActivateSpecial args = new(ActivationContext.CrossLine, entity, DummyLine, true);
        if (WorldStatic.World.SpecialManager.TryAddActivatedLineSpecial(args) && !DummyLine.Flags.Repeat)
            DummyLine.SetActivated(false);
    }

    public static bool CreateLineEffectSpecial(EntityFrame frame, LineSpecial lineSpecial,
        out LineFlags flags, ref SpecialArgs specialArgs)
    {
        flags = new LineFlags(MapLineFlags.Doom(0));
        var specialType = VanillaLineSpecTranslator.Translate(ref flags, (VanillaLineSpecialType)frame.DehackedMisc1,
            frame.DehackedMisc2, ref specialArgs, out LineActivationType activationType, out LineSpecialCompatibility compat);

        if (specialType == ZDoomLineSpecialType.None)
            return false;

        lineSpecial.Set(specialType, activationType, compat);
        return true;
    }

    public static void A_WeaponBulletAttack(Entity entity)
    {
        if (entity.PlayerObj == null || !GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        var spreadAngle = MathHelper.ToRadians(MathHelper.FromFixed(frame.DehackedArgs1));
        var spreadPitch = MathHelper.ToRadians(MathHelper.FromFixed(frame.DehackedArgs2));
        var bullets = frame.DehackedArgs3;
        var damage = frame.DehackedArgs4;
        var mod = Math.Max(frame.DehackedArgs5, 1);

        WorldStatic.World.FirePlayerHitscanBullets(entity.PlayerObj, bullets, spreadAngle, spreadPitch, entity.PlayerObj.PitchRadians, Constants.EntityShootDistance,
            WorldStatic.World.Config.Game.AutoAim, DamageAttackFunction, new DamageFuncParams(true, entity, damage, mod));
    }

    public static void A_WeaponMeleeAttack(Entity entity)
    {
        if (entity.PlayerObj == null || !GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        var damage = frame.DehackedArgs1;
        var mod = Math.Max(frame.DehackedArgs2, 1);
        var berserkFactor = MathHelper.FromFixed(frame.DehackedArgs3);
        var sound = frame.DehackedArgs4;
        var range = frame.DehackedArgs5 == 0 ? entity.Properties.MeleeRange : MathHelper.FromFixed(frame.DehackedArgs5);

        GetDehackedSound(sound, out var hitSound);
        PlayerMelee(entity.PlayerObj, damage, mod, berserkFactor, range, hitSound);
    }

    private static void A_WeaponSound(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        int sound = frame.DehackedArgs1;
        Attenuation attenuation = frame.DehackedArgs2 == 0 ? Attenuation.Default : Attenuation.None;
        PlayDehackedSound(entity, sound, attenuation, SoundChannel.Weapon);
    }

    private static void A_WeaponJump(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        int state = frame.DehackedArgs1;
        int chance = frame.DehackedArgs2;

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (WorldStatic.Random.NextByte() < chance && entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
        {
            var player = entity.PlayerObj!;
            if (player.WeaponFlashState)
                player.Weapon!.FlashState.SetState(entity, newFrame);
            else
                player.Weapon!.FrameState.SetState(entity, newFrame);
        }
    }

    private static void A_ConsumeAmmo(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        int amount = frame.DehackedArgs1;
        if (amount == 0 && entity.PlayerObj != null && entity.PlayerObj.Weapon != null)
            amount = entity.PlayerObj.Weapon.Definition.Properties.Weapons.AmmoUse;

        if (amount < 0)
            entity.PlayerObj!.AddAmmo(-amount);
        else
            entity.PlayerObj!.DecreaseAmmo(amount);
    }

    public static void A_CheckAmmo(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        Weapon weapon = entity.PlayerObj!.Weapon!;
        int state = frame.DehackedArgs1;
        int amount = frame.DehackedArgs2 == 0 ? weapon.Definition.Properties.Weapons.AmmoUse : frame.DehackedArgs2;
        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (entity.PlayerObj!.Inventory.Amount(weapon.Definition.Properties.Weapons.AmmoType) < amount &&
            entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
        {
            var player = entity.PlayerObj!;
            if (player.WeaponFlashState)
                weapon.FlashState.SetState(entity, newFrame);
            else
                weapon.FrameState.SetState(entity, newFrame);
        }
    }

    public static void A_FireRailGun(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;

        entity.PlayerObj.DecreaseAmmoCompatibility();
        WorldStatic.SoundManager.CreateSoundOn(entity, "weapons/railgf",
            new SoundParams(entity, channel: entity.WeaponSoundChannel,
            context: new SoundContext(SoundEventType.WeaponFired, ushort.MaxValue / 2, ushort.MaxValue, 100)));
        entity.PlayerObj.Weapon?.SetFlashState();
        WorldStatic.World.FireHitscan(entity, entity.AngleRadians, entity.PlayerObj.PitchRadians, 8192, 150,
            HitScanOptions.PassThroughEntities | HitScanOptions.DrawRail, railColor: new Vec3F(0.2f, 0.5f, 1f));
    }

    private static void A_RefireTo(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        int state = frame.DehackedArgs1;
        bool checkAmmo = frame.DehackedArgs2 == 0;

        if (entity.PlayerObj!.PendingWeapon != null || entity.IsDead() || !entity.PlayerObj!.TickCommand.Has(TickCommands.Attack))
            return;

        if (checkAmmo && !entity.PlayerObj!.CheckAmmo())
            return;

        Weapon weapon = entity.PlayerObj!.Weapon!;
        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
        {
            if (entity.PlayerObj!.WeaponFlashState)
                weapon.FlashState.SetState(entity, newFrame);
            else
                weapon.FrameState.SetState(entity, newFrame);
        }
    }

    private static void A_GunFlashTo(Entity entity)
    {
        if (!GetPlayerWeaponFrame(entity, out EntityFrame? frame) || entity.IsDead())
            return;

        Weapon weapon = entity.PlayerObj!.Weapon!;
        int state = frame.DehackedArgs1;
        bool thirdPersonFrame = frame.DehackedArgs2 == 0;

        if (thirdPersonFrame)
            entity.PlayerObj!.FrameState.SetState(entity, entity.Definition, Constants.FrameStates.Missile);

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            weapon.SetFlashState(newFrame);
    }

    private static void A_WeaponAlert(Entity entity)
    {
        WorldStatic.World.NoiseAlert(entity, entity);
    }

    private static void A_SpawnObject(Entity entity)
    {
        if (!GetDehackedActorDefinition(entity.FrameState.Frame.DehackedArgs1, out var def))
            return;

        var angle = entity.AngleRadians + MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2));
        var xOffset = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs3);
        var yOffset = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs4);
        var zOffset = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs5);
        var xVelocity = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs6);
        var yVelocity = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs7);
        var zVelocity = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs8);

        var offset = Vec2D.Rotate(xOffset, yOffset, angle);
        var velocity = Vec2D.Rotate(xVelocity, yVelocity, angle);
        var spawnPos = new Vec3D(entity.Position.X + offset.X, entity.Position.Y + offset.Y, entity.Position.Z + zOffset);

        var createdEntity = WorldStatic.EntityManager.Create(def, spawnPos, 0, angle, 0, default);
        if (createdEntity == null)
            return;

        // Doom didn't clamp between floor/ceiling in P_SpawnMobj. P_TryMove would next clear the velocity so only set if valid.
        if (createdEntity.Position.Z == spawnPos.Z)
        {
            createdEntity.Velocity.X = velocity.X;
            createdEntity.Velocity.Y = velocity.Y;
        }
        createdEntity.Velocity.Z = zVelocity;

        if (entity.Definition.Type == EntityType.Blood)
        {
            createdEntity.Definition.Type = EntityType.Blood;
            createdEntity.SetOwner(entity.Owner());
        }

        if (!createdEntity.Definition.Flags.Missile() && !createdEntity.Definition.Flags.MbfBouncer())
            return;

        if (entity.Definition.Flags.Missile() || entity.Definition.Flags.MbfBouncer())
        {
            createdEntity.SetOwner(entity.Owner());
            createdEntity.SetTarget(entity.Target());
            createdEntity.SetTracer(entity.Tracer());
        }
        else
        {
            createdEntity.SetOwner(entity);
            createdEntity.SetTarget(entity);
            createdEntity.SetTracer(entity.Target());
        }
    }

    // The pitch gets inverted in dsda...
    private static double GetDehackedProjectilePitch(int fixedPitch) =>
        MathHelper.ToRadians(MathHelper.FromFixed(fixedPitch)) * -1;

    private static void A_WeaponProjectile(Entity entity)
    {
        if (entity.PlayerObj == null || !GetPlayerWeaponFrame(entity, out EntityFrame? frame))
            return;

        if (!GetDehackedActorDefinition(frame.DehackedArgs1, out var projectileDef))
            return;

        double angle = MathHelper.ToRadians(MathHelper.FromFixed(frame.DehackedArgs2));
        double pitch = GetDehackedProjectilePitch(frame.DehackedArgs3);
        double offsetXY = MathHelper.FromFixed(frame.DehackedArgs4);
        double zOffset = MathHelper.FromFixed(frame.DehackedArgs5);
        FireProjectile(entity, null, projectileDef, angle, pitch, offsetXY, zOffset, WorldStatic.World.Config.Game.AutoAim);
    }

    private static void A_MonsterProjectile(Entity entity)
    {
        var target = entity.Target();
        if (target == null || !GetDehackedActorDefinition(entity.FrameState.Frame.DehackedArgs1, out var projectileDef))
            return;

        var angle = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2));
        var pitchOffset = GetDehackedProjectilePitch(entity.FrameState.Frame.DehackedArgs3);
        var offsetXY = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs4);
        var zOffset = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs5);

        A_FaceTarget(entity);
        var projectile = FireProjectile(entity, target, projectileDef, angle, pitchOffset, offsetXY, zOffset, true);
        projectile?.SetTracer(target);
    }

    public static void A_MonsterBulletAttack(Entity entity)
    {
        if (entity.Target() == null)
            return;

        var spreadAngle = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs1));
        var spreadPitch = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2));
        var bullets = entity.FrameState.Frame.DehackedArgs3;
        var damage = entity.FrameState.Frame.DehackedArgs4;
        var mod = Math.Max(entity.FrameState.Frame.DehackedArgs5, 0);

        A_FaceTarget(entity);
        entity.PlayAttackSound();
        WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, Constants.EntityShootDistance, out var pitch, out _);

        for (int i = 0; i < bullets; i++)
        {
            var angle = entity.AngleRadians + (WorldStatic.Random.NextDiff() * spreadAngle / 255);
            var newPitch = pitch + (WorldStatic.Random.NextDiff() * spreadPitch / 255);
            WorldStatic.World.FireHitscan(entity, angle, newPitch, Constants.EntityShootDistance,
               damage * ((WorldStatic.Random.NextByte() % mod) + 1));
        }
    }

    public static void A_MonsterMeleeAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        var damage = entity.FrameState.Frame.DehackedArgs1;
        var mod = Math.Max(entity.FrameState.Frame.DehackedArgs2, 1);
        var sound = entity.FrameState.Frame.DehackedArgs3;
        var range = entity.FrameState.Frame.DehackedArgs4 == 0 ? entity.Properties.MeleeRange : MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs4);

        if (entity.InMeleeRange(target, range))
        {
            damage = (WorldStatic.Random.NextByte() % mod + 1) * damage;
            WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal);
            GetDehackedSound(sound, out string? hitSound);
            if (!string.IsNullOrEmpty(hitSound))
                WorldStatic.SoundManager.CreateSoundOn(entity, hitSound, new SoundParams(entity));
        }
    }

    public static void A_RadiusDamage(Entity entity)
    {
        int maxDamage = entity.FrameState.Frame.DehackedArgs1;
        Entity? attackSource = entity.Owner() ?? entity.Target();
        WorldStatic.World.RadiusExplosion(entity, attackSource, entity.FrameState.Frame.DehackedArgs2, maxDamage);
    }

    private static void A_NoiseAlert(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        WorldStatic.World.NoiseAlert(target, entity);
    }

    public static void A_HealChase(Entity entity)
    {
        int state = entity.FrameState.Frame.DehackedArgs1;
        int sound = entity.FrameState.Frame.DehackedArgs2;

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (!entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
        {
            A_Chase(entity);
            return;
        }

        GetDehackedSound(sound, out string? healSound);
        if (!WorldStatic.World.HealChase(entity, newFrame, healSound ?? string.Empty))
            A_Chase(entity);
    }

    public static void A_SeekTracer(Entity entity)
    {
        var threshold = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs1));
        var maxTurnAngle = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2));

        WorldStatic.World.TracerSeek(entity, threshold, maxTurnAngle, SetTracerAngleMbf21, SeekTracerVelocityZ);
    }

    private static void SetTracerAngleMbf21(Entity entity, Entity tracer, double threshold, double maxTurnAngle)
    {
        var current = MathHelper.GetPositiveAngle(entity.AngleRadians);
        var target = MathHelper.GetPositiveAngle(entity.Position.Angle(tracer.Position));

        double delta;
        bool clockwise;

        if (target > current)
        {
            var diff = target - current;
            if (diff > MathHelper.Pi)
            {
                delta = MathHelper.TwoPi - diff;
                clockwise = false;
            }
            else
            {
                delta = diff;
                clockwise = true;
            }
        }
        else
        {
            var diff = current - target;
            if (diff > MathHelper.Pi)
            {
                delta = MathHelper.TwoPi - diff;
                clockwise = true;
            }
            else
            {
                delta = diff;
                clockwise = false;
            }
        }

        if (delta > threshold)
        {
            delta *= 0.5;
            delta = Math.Min(delta, maxTurnAngle);
        }

        if (clockwise)
            entity.AngleRadians += delta;
        else
            entity.AngleRadians -= delta;
    }

    private static void SetTracerAngleDoom(Entity entity, Entity tracer, double threshold, double maxTurnAngle)
    {
        // Doom's angles were always 0-360 and did not allow negatives (thank you arithmetic overflow)
        // To keep this code familiar GetPositiveAngle will keep angle between 0 and 2pi
        var exact = MathHelper.GetPositiveAngle(entity.Position.Angle(tracer.Position));
        var currentAngle = MathHelper.GetPositiveAngle(entity.AngleRadians);
        var diff = MathHelper.GetPositiveAngle(exact - currentAngle);

        if (!MathHelper.AreEqual(exact, currentAngle))
        {
            if (diff > Math.PI)
            {
                entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians - maxTurnAngle);
                if (MathHelper.GetPositiveAngle(exact - entity.AngleRadians) < threshold)
                    entity.AngleRadians = exact;
            }
            else
            {
                entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians + maxTurnAngle);
                if (MathHelper.GetPositiveAngle(exact - entity.AngleRadians) > threshold)
                    entity.AngleRadians = exact;
            }
        }
    }

    private static double SeekTracerVelocityZ(Entity tracer, Entity target)
    {
        double distance = tracer.Position.ApproximateDistance2D(target.Position);
        double z = target.Position.Z + (target.Height / 2) - tracer.Position.Z;
        return GetTracerSlope(z, distance, tracer.Definition.Properties.MissileMovementSpeed);
    }

    private static void A_FindTracer(Entity entity)
    {
        if (entity.Tracer() != null)
            return;

        var fov = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs1));
        var blocks = entity.FrameState.Frame.DehackedArgs2 == 0 ? 10 : entity.FrameState.Frame.DehackedArgs2;
        WorldStatic.World.SetNewTracerTarget(entity, fov, blocks * 128);
    }

    private static void A_ClearTracer(Entity entity)
    {
        entity.SetTracer(null);
    }

    private static void A_JumpIfHealthBelow(Entity entity)
    {
        int state = entity.FrameState.Frame.DehackedArgs1;
        int health = entity.FrameState.Frame.DehackedArgs2;

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (entity.Health < health && entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            entity.FrameState.SetState(entity, newFrame);
    }

    private static void A_JumpIfTargetInSight(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        int state = entity.FrameState.Frame.DehackedArgs1;
        double fov = MathHelper.ToRadians(MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2));
        JumpToStateIfInSight(entity, target, state, fov);
    }

    private static void A_JumpIfTargetCloser(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;

        int state = entity.FrameState.Frame.DehackedArgs1;
        double distance = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2);

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (distance > entity.Position.ApproximateDistance2D(target.Position) &&
            entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            entity.FrameState.SetState(entity, newFrame);
    }

    private static void A_JumpIfTracerInSight(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer == null)
            return;

        int state = entity.FrameState.Frame.DehackedArgs1;
        double fov = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2);
        JumpToStateIfInSight(entity, tracer, state, fov);
    }

    private static void A_JumpIfTracerCloser(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer == null)
            return;

        int state = entity.FrameState.Frame.DehackedArgs1;
        double distance = MathHelper.FromFixed(entity.FrameState.Frame.DehackedArgs2);

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (distance > entity.Position.ApproximateDistance2D(tracer.Position) &&
            entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            entity.FrameState.SetState(entity, newFrame);
    }

    public static void A_JumpIfFlagsSet(Entity entity)
    {
        int state = entity.FrameState.Frame.DehackedArgs1;
        uint flags = (uint)entity.FrameState.Frame.DehackedArgs2;
        uint flags2 = (uint)entity.FrameState.Frame.DehackedArgs3;

        if (flags != 0 && !DehackedApplier.CheckEntityFlags(entity, flags))
            return;
        if (flags2 != 0 && !DehackedApplier.CheckEntityFlagsMbf21(entity, flags2))
            return;

        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            entity.FrameState.SetState(entity, newFrame);
    }

    public static void A_AddFlags(Entity entity)
    {
        uint flags1 = (uint)entity.FrameState.Frame.DehackedArgs1;
        uint flags2 = (uint)entity.FrameState.Frame.DehackedArgs2;

        DehackedApplier.SetEntityFlags(null, entity, ref entity.Flags, flags1, false);
        DehackedApplier.SetEntityFlagsMbf21(null, entity, ref entity.Flags, flags2, false);
    }

    public static void A_RemoveFlags(Entity entity)
    {
        uint flags1 = ~(uint)entity.FrameState.Frame.DehackedArgs1;
        uint flags2 = ~(uint)entity.FrameState.Frame.DehackedArgs2;

        DehackedApplier.SetEntityFlags(null, entity, ref entity.Flags, flags1, true);
        DehackedApplier.SetEntityFlagsMbf21(null, entity, ref entity.Flags, flags2, true);
    }

    public static void A_ClosetLook(Entity entity)
    {
        var soundTarget = entity.Sector.SoundTarget.Get();
        if (soundTarget != null && entity.ValidEnemyTarget(soundTarget))
        {
            entity.SetTarget(soundTarget);
            entity.SetClosetChase();
        }
    }

    public static void A_ClosetChase(Entity entity)
    {
        var target = entity.Target();
        if (target == null || target.IsDead())
        {
            if (!entity.SetNewTarget(true))
                entity.SetClosetLook();
            return;
        }

        entity.SetNewChaseDirection();
    }

    private static void JumpToStateIfInSight(Entity from, Entity to, int state, double fov)
    {
        var entityFrameTable = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
        if (!entityFrameTable.VanillaFrameMap.TryGetValue(state, out EntityFrame? newFrame))
            return;

        if (fov != 0 && !WorldStatic.World.InFieldOfView(from, to, fov))
            return;

        if (!WorldStatic.World.CheckLineOfSight(from, to))
            return;

        from.FrameState.SetState(from, newFrame);
    }

    private static bool GetDehackedActorDefinition(int index, [NotNullWhen(true)] out EntityDefinition? def)
    {
        var dehacked = WorldStatic.World.ArchiveCollection.Definitions.DehackedDefinition;
        if (dehacked == null)
        {
            def = null;
            return false;
        }

        return dehacked.GetEntityDefinition(index, out def);
    }

    private static Entity? FireEnemyProjectile(Entity entity, Entity target, EntityDefinition def, double zOffset = 0)
    {
        return WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PitchTo(entity.Position, target),
            Constants.EntityShootDistance, false, def, out _, zOffset: zOffset);
    }

    private static Entity? FireProjectile(Entity entity, Entity? target, EntityDefinition projectileDef, double addAngle, double addPitch, double offsetXY, double zOffset, bool autoAim)
    {
        double firePitch = 0;
        if (entity.PlayerObj != null)
            firePitch = entity.PlayerObj.PitchRadians;

        if (target != null)
            firePitch = entity.PitchTo(entity.Position, target);

        var createdEntity = WorldStatic.World.FireProjectile(entity, entity.AngleRadians, firePitch, Constants.EntityShootDistance, autoAim, projectileDef,
            out var autoAimEntity, addAngle: addAngle, addPitch: addPitch, zOffset: zOffset);
        if (createdEntity == null)
            return null;

        if (offsetXY != 0)
        {
            var offset = Vec2D.UnitCircle(entity.AngleRadians - MathHelper.HalfPi);
            createdEntity.Position.X += offset.X * offsetXY;
            createdEntity.Position.Y += offset.Y * offsetXY;
        }

        createdEntity.SetTracer(autoAimEntity);
        return createdEntity;
    }

    private static void PlayerMelee(Player player, int damageBase, int mod, double berserkFactor, double range, string? hitSound)
    {
        double damage = (WorldStatic.Random.NextByte() % mod + 1) * damageBase;
        if (player.Inventory.IsPowerupActive(PowerupType.Strength))
            damage *= berserkFactor;

        double angle = player.AngleRadians + (WorldStatic.Random.NextDiff() * Constants.MeleeAngle / 255);
        double pitch = player.PitchRadians;
        if (WorldStatic.World.Config.Game.AutoAim && WorldStatic.World.GetAutoAimEntity(player, player.HitscanAttackPos, player.AngleRadians, range, out var autoAimPitch, out _))
            pitch = autoAimPitch;
            
        Entity? hitEntity = WorldStatic.World.FireHitscan(player, angle, pitch, range, (int)damage);
        if (hitEntity == null)
            return;

        player.AngleRadians = player.Position.Angle(hitEntity.Position);
        if (!string.IsNullOrEmpty(hitSound))
            WorldStatic.World.SoundManager.CreateSoundOn(player, hitSound,
                new SoundParams(player, channel: player.WeaponSoundChannel,
                context: new SoundContext(SoundEventType.MeleeWeaponHit, ushort.MaxValue, 0, 100)));
    }

    private static bool GetPlayerWeaponFrame(Entity entity, [NotNullWhen(true)] out EntityFrame? frame)
    {
        if (entity.PlayerObj == null || entity.PlayerObj.Weapon == null)
        {
            frame = null;
            return false;
        }

        var weapon = entity.PlayerObj.Weapon;
        if (entity.PlayerObj.WeaponFlashState)
            frame = weapon.FlashState.Frame;
        else
            frame = weapon.FrameState.Frame;

        return true;
    }

    private static void PlayDehackedSound(Entity entity, int soundIndex, Attenuation attenuation, SoundChannel channel)
    {
        if (!GetDehackedSound(soundIndex, out string? soundName))
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, soundName, new SoundParams(entity, attenuation: attenuation, channel: channel));
    }

    private static bool GetDehackedSound(int soundIndex, [NotNullWhen(true)] out string? soundName)
    {
        var dehacked = WorldStatic.World.ArchiveCollection.Definitions.DehackedDefinition;
        if (dehacked == null || !dehacked.GetSoundName(soundIndex, out soundName))
        {
            soundName = string.Empty;
            return false;
        }

        return true;
    }

    private static double GetTracerSlope(double z, double distance, double speed)
    {
        distance /= speed;
        if (distance < 1)
            distance = 1;
        return z / distance;
    }

    private static int DamageAttackFunction(DamageFuncParams damageParams)
    {
        return damageParams.Arg0 * ((WorldStatic.World.Random.NextByte() % damageParams.Arg1) + 1);
    }
}
