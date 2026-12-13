using System;
using System.Text;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Core.ViewModelCollection;
using TaleWorlds.Core.ViewModelCollection.ImageIdentifiers;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.TwoDimension;

namespace BannerlordVR.VR
{
    /// <summary>
    /// The holster map (module/GUI/Prefabs/BvrHolsterMap.xml): the player in the middle,
    /// each weapon's box at the shoulder or hip it hangs on, two on one spot stacked.
    /// Shown right of the pause menu (VrHolsterMapLayer) and in the VR Settings window's
    /// Holsters tab. Read like a mirror: the player's left is on the left.
    ///
    /// In a mission the spots are VrHolsterView's live ones (a weapon not sheathed yet
    /// this mission has none). Out of one - the campaign map - each item shows where it
    /// hung last this session.
    /// </summary>
    internal sealed class VrHolsterMapVM : ViewModel
    {
        private const int Slots = 4;

        private readonly SpriteCategory _inventorySprites;   // the slot frames; null if someone else loaded it
        private string _signature;
        private bool _isVisible, _hasLoose;
        private bool _lsEmpty = true, _rsEmpty = true, _lhEmpty = true, _rhEmpty = true;
        private CharacterViewModel _character;

        public VrHolsterMapVM()
        {
            LeftShoulder = new MBBindingList<VrHolsterItemVM>();
            RightShoulder = new MBBindingList<VrHolsterItemVM>();
            LeftHip = new MBBindingList<VrHolsterItemVM>();
            RightHip = new MBBindingList<VrHolsterItemVM>();
            Loose = new MBBindingList<VrHolsterItemVM>();
            try
            {
                if (UIResourceManager.SpriteData.SpriteCategories.TryGetValue("ui_inventory", out SpriteCategory c) && !c.IsLoaded)
                    _inventorySprites = UIResourceManager.LoadSpriteCategory("ui_inventory");
            }
            catch (Exception ex)
            {
                VrLog.Error("Holster map: could not load the inventory sprites.", ex);
            }
            Refresh();
        }

        [DataSourceProperty] public string TitleText => "Holsters";
        [DataSourceProperty] public string LeftText => "Left";
        [DataSourceProperty] public string RightText => "Right";
        [DataSourceProperty] public string LooseText => "Not holstered yet";
        [DataSourceProperty] public MBBindingList<VrHolsterItemVM> LeftShoulder { get; }
        [DataSourceProperty] public MBBindingList<VrHolsterItemVM> RightShoulder { get; }
        [DataSourceProperty] public MBBindingList<VrHolsterItemVM> LeftHip { get; }
        [DataSourceProperty] public MBBindingList<VrHolsterItemVM> RightHip { get; }
        [DataSourceProperty] public MBBindingList<VrHolsterItemVM> Loose { get; }

        [DataSourceProperty] public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value, nameof(IsVisible)); }
        [DataSourceProperty] public bool HasLoose { get => _hasLoose; set => Set(ref _hasLoose, value, nameof(HasLoose)); }
        [DataSourceProperty] public bool LeftShoulderEmpty { get => _lsEmpty; set => Set(ref _lsEmpty, value, nameof(LeftShoulderEmpty)); }
        [DataSourceProperty] public bool RightShoulderEmpty { get => _rsEmpty; set => Set(ref _rsEmpty, value, nameof(RightShoulderEmpty)); }
        [DataSourceProperty] public bool LeftHipEmpty { get => _lhEmpty; set => Set(ref _lhEmpty, value, nameof(LeftHipEmpty)); }
        [DataSourceProperty] public bool RightHipEmpty { get => _rhEmpty; set => Set(ref _rhEmpty, value, nameof(RightHipEmpty)); }

        [DataSourceProperty]
        public CharacterViewModel Character
        {
            get => _character;
            set
            {
                if (value == _character)
                    return;
                _character = value;
                OnPropertyChangedWithValue(value, nameof(Character));
            }
        }

        private void Set(ref bool field, bool value, string name)
        {
            if (field == value)
                return;
            field = value;
            OnPropertyChangedWithValue(value, name);
        }

        /// <summary>Cheap when nothing moved: rebuilt only when an item or a spot changes.</summary>
        internal void Refresh()
        {
            try
            {
                var items = new ItemObject[Slots];
                var spots = new int[Slots];
                var stacks = new bool[Slots];
                BasicCharacterObject who = null;
                Equipment body = null;

                Agent agent = Mission.Current?.MainAgent;
                if (agent != null && agent.IsActive())
                {
                    who = agent.Character;
                    body = agent.SpawnEquipment;
                    for (int k = 0; k < Slots; k++)
                    {
                        items[k] = agent.Equipment[(EquipmentIndex)k].Item;
                        spots[k] = items[k] != null ? VrHolsterView.SpotOf(k, out stacks[k]) : -1;
                    }
                }
                else if (Mission.Current == null && Campaign.Current != null && Hero.MainHero != null)
                {
                    who = Hero.MainHero.CharacterObject;
                    body = Hero.MainHero.BattleEquipment;
                    Equipment eq = body;
                    for (int k = 0; k < Slots; k++)
                    {
                        items[k] = eq[(EquipmentIndex)k].Item;
                        spots[k] = items[k] != null
                            ? VrHolsterView.LastSpot(VrHolsterView.KeyFor(j => eq[(EquipmentIndex)j].Item?.StringId, k, items[k]), out stacks[k])
                            : -1;
                    }
                }

                var sig = new StringBuilder(who?.StringId ?? "-");
                for (int k = 0; k < Slots; k++)
                    sig.Append('|').Append(items[k]?.StringId).Append(':').Append(spots[k]).Append(stacks[k] ? "s" : "");
                string signature = sig.ToString();
                if (signature == _signature)
                    return;
                _signature = signature;

                Rebuild(who, body, items, spots, stacks);
            }
            catch (Exception ex)
            {
                VrLog.Error("Holster map: refresh failed.", ex);
                IsVisible = false;
            }
        }

        private void Rebuild(BasicCharacterObject who, Equipment body, ItemObject[] items, int[] spots, bool[] stacks)
        {
            foreach (var list in new[] { LeftShoulder, RightShoulder, LeftHip, RightHip, Loose })
            {
                foreach (VrHolsterItemVM i in list)
                    i.OnFinalize();
                list.Clear();
            }

            IsVisible = who != null;
            if (who == null)
            {
                Character?.OnFinalize();
                Character = null;
                return;
            }

            // The first on a spot on top, the stacked second (drawn with a stick or
            // thumbrest held) under it.
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < Slots; k++)
                {
                    if (items[k] == null || stacks[k] != (pass == 1))
                        continue;
                    List(spots[k]).Add(new VrHolsterItemVM(items[k]));
                }

            LeftShoulderEmpty = LeftShoulder.Count == 0;
            RightShoulderEmpty = RightShoulder.Count == 0;
            LeftHipEmpty = LeftHip.Count == 0;
            RightHipEmpty = RightHip.Count == 0;
            HasLoose = Loose.Count > 0;

            // The body without its weapons (they are in the boxes) and without a horse.
            Equipment shown = body.Clone(cloneWithoutWeapons: true);
            shown[EquipmentIndex.Horse] = EquipmentElement.Invalid;
            shown[EquipmentIndex.HorseHarness] = EquipmentElement.Invalid;
            var character = new CharacterViewModel();
            character.FillFrom(who);
            character.SetEquipment(shown);
            Character?.OnFinalize();
            Character = character;
        }

        private MBBindingList<VrHolsterItemVM> List(int spot)
        {
            switch (spot)
            {
                case 0: return LeftShoulder;
                case 1: return RightShoulder;
                case 2: return LeftHip;
                case 3: return RightHip;
                default: return Loose;
            }
        }

        public override void OnFinalize()
        {
            base.OnFinalize();
            foreach (var list in new[] { LeftShoulder, RightShoulder, LeftHip, RightHip, Loose })
                foreach (VrHolsterItemVM i in list)
                    i.OnFinalize();
            Character?.OnFinalize();
            try
            {
                _inventorySprites?.Unload();
            }
            catch (Exception ex)
            {
                VrLog.Error("Holster map: could not unload the inventory sprites.", ex);
            }
        }
    }

    internal sealed class VrHolsterItemVM : ViewModel
    {
        public VrHolsterItemVM(ItemObject item)
        {
            ImageIdentifier = new ItemImageIdentifierVM(item);
        }

        [DataSourceProperty] public ItemImageIdentifierVM ImageIdentifier { get; }

        public override void OnFinalize()
        {
            base.OnFinalize();
            ImageIdentifier?.OnFinalize();
        }
    }
}
