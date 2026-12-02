version "5.0.0"

// Helion built-in ZScript base definitions bridged to Helion's native bindings
// and existing Assets/Assets/Actors/ Doom/Chex definitions.

const HELION_ZSCRIPT = 1;

// Standard Doom actor class stubs so ZScript mods can inherit from or `replaces` classic actors
class ZombieMan : Actor native {}
class ShotgunGuy : Actor native {}
class ChaingunGuy : Actor native {}
class DoomImp : Actor native {}
class Demon : Actor native {}
class Spectre : Demon native {}
class LostSoul : Actor native {}
class Cacodemon : Actor native {}
class HellKnight : Actor native {}
class BaronOfHell : Actor native {}
class Arachnotron : Actor native {}
class PainElemental : Actor native {}
class Revenant : Actor native {}
class Fatso : Actor native {}
class Archvile : Actor native {}
class SpiderMastermind : Actor native {}
class Cyberdemon : Actor native {}
class WolfensteinSS : Actor native {}
class CommanderKeen : Actor native {}
class BossBrain : Actor native {}
class ExplosiveBarrel : Actor native {}

// Projectiles & FX
class DoomImpBall : Actor native {}
class CacodemonBall : Actor native {}
class BaronBall : Actor native {}
class ArachnotronPlasma : Actor native {}
class RevenantTracer : Actor native {}
class FatShot : Actor native {}
class Rocket : Actor native {}
class PlasmaBall : Actor native {}
class BFGBall : Actor native {}
class BulletPuff : Actor native {}
class Blood : Actor native {}
class TeleportFog : Actor native {}

// Pickups & Items
class HealthBonus : Inventory native {}
class ArmorBonus : Inventory native {}
class Stimpack : Inventory native {}
class Medikit : Inventory native {}
class Soulsphere : Inventory native {}
class Megasphere : Inventory native {}
class GreenArmor : Inventory native {}
class BlueArmor : Inventory native {}
class Berserk : Inventory native {}
class BlurSphere : Inventory native {}
class InvulnerabilitySphere : Inventory native {}
class RadSuit : Inventory native {}
class Allmap : Inventory native {}
class Infrared : Inventory native {}
class Backpack : Inventory native {}
class Clip : Ammo native {}
class ClipBox : Ammo native {}
class Shell : Ammo native {}
class ShellBox : Ammo native {}
class RocketAmmo : Ammo native {}
class RocketBox : Ammo native {}
class Cell : Ammo native {}
class CellPack : Ammo native {}
class BlueCard : Inventory native {}
class YellowCard : Inventory native {}
class RedCard : Inventory native {}
class BlueSkull : Inventory native {}
class YellowSkull : Inventory native {}
class RedSkull : Inventory native {}

// Weapons
class Fist : Weapon native {}
class Chainsaw : Weapon native {}
class Pistol : Weapon native {}
class Shotgun : Weapon native {}
class SuperShotgun : Weapon native {}
class Chaingun : Weapon native {}
class RocketLauncher : Weapon native {}
class PlasmaRifle : Weapon native {}
class BFG9000 : Weapon native {}
