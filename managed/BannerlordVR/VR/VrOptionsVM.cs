using System;
using System.Collections.Generic;
using BannerlordVR.Interop;
using TaleWorlds.Core.ViewModelCollection.Selector;
using TaleWorlds.Library;

namespace BannerlordVR.VR
{
    /// <summary>
    /// The settings window's view models. Their property names are the ones the
    /// game's own Options prefabs bind to (Options.xml, OptionsGroupedPage.xml,
    /// OptionItem.xml), so the window is built from the vanilla widgets, brushes
    /// and sprites and looks like the game's Options screen. Our copies of those
    /// prefabs (module/GUI/Prefabs/Bvr*.xml) add only step buttons, info rows and
    /// per-row visibility.
    ///
    /// Every row reads and writes a BvrOverlayState - the in-headset panel's
    /// struct - so a change goes through VrMenu's own apply-and-save path.
    /// </summary>
    internal delegate void VrOptionSetter(ref BvrOverlayState s, float v);

    internal sealed class VrOptionsVM : ViewModel
    {
        private readonly Action _done;
        private readonly Action _cancel;
        private int _categoryIndex;

        public VrOptionsVM(IList<VrOptionCategoryVM> categories, Action done, Action cancel)
        {
            _done = done;
            _cancel = cancel;
            Categories = categories;
            HolsterMap = new VrHolsterMapVM();
        }

        /// <summary>The holster map in the right panel, on the Holsters tab only.</summary>
        [DataSourceProperty] public VrHolsterMapVM HolsterMap { get; }
        [DataSourceProperty] public bool ShowHolsterMap => Tab(CategoryIndex)?.Name == "Holsters";

        public override void OnFinalize()
        {
            base.OnFinalize();
            HolsterMap.OnFinalize();
        }

        internal readonly IList<VrOptionCategoryVM> Categories;

        private VrOptionCategoryVM Tab(int i) => i < Categories.Count ? Categories[i] : null;

        [DataSourceProperty] public string OptionsLbl => "VR Settings";
        [DataSourceProperty] public string DoneLbl => "Done";
        [DataSourceProperty] public string CancelLbl => "Cancel";
        [DataSourceProperty] public VrOptionCategoryVM Tab0 => Tab(0);
        [DataSourceProperty] public VrOptionCategoryVM Tab1 => Tab(1);
        [DataSourceProperty] public VrOptionCategoryVM Tab2 => Tab(2);
        [DataSourceProperty] public VrOptionCategoryVM Tab3 => Tab(3);
        [DataSourceProperty] public VrOptionCategoryVM Tab4 => Tab(4);
        [DataSourceProperty] public VrOptionCategoryVM Tab5 => Tab(5);
        [DataSourceProperty] public VrOptionCategoryVM Tab6 => Tab(6);

        [DataSourceProperty]
        public int CategoryIndex
        {
            get => _categoryIndex;
            set
            {
                if (value == _categoryIndex)
                    return;
                _categoryIndex = value;
                OnPropertyChangedWithValue(value, nameof(CategoryIndex));
                OnPropertyChangedWithValue(ShowHolsterMap, nameof(ShowHolsterMap));
            }
        }

        internal void StepCategory(int dir) =>
            CategoryIndex = (CategoryIndex + dir + Categories.Count) % Categories.Count;

        public void ExecuteDone() => _done();
        public void ExecuteCancel() => _cancel();

        /// <summary>The red warning shown when quad views are turned on.</summary>
        private bool _showQuadWarning;

        [DataSourceProperty]
        public bool ShowQuadWarning
        {
            get => _showQuadWarning;
            set { if (value != _showQuadWarning) { _showQuadWarning = value; OnPropertyChangedWithValue(value, nameof(ShowQuadWarning)); } }
        }

        [DataSourceProperty] public string QuadWarningTitle => "Foveated Rendering (Quad Views)";
        [DataSourceProperty] public string QuadWarningText =>
            "Quad views can crash the game on some hardware.\n\n"
            + "If the game crashes, turn Foveated rendering (quad views) off here. If the game crashes before you "
            + "can reach this setting, delete Documents\\Mount and Blade II Bannerlord\\Configs\\BannerlordVR.cfg "
            + "(this resets every VR setting).";
        [DataSourceProperty] public string QuadWarningOk => "OK";

        /// <summary>OK = seen: the popup never shows again (the row's red note stays).
        /// Esc only closes it.</summary>
        public void ExecuteCloseQuadWarning()
        {
            ShowQuadWarning = false;
            VrConfig.Save("quad_warning_seen", "1");
        }
    }

    internal sealed class VrOptionCategoryVM : ViewModel
    {
        private readonly Action<VrOptionCategoryVM> _reset;

        public VrOptionCategoryVM(string name, Action<VrOptionCategoryVM> reset)
        {
            Name = name;
            _reset = reset;
            Groups = new MBBindingList<VrOptionGroupVM>();
            BaseOptions = new MBBindingList<VrOptionVM>();
        }

        [DataSourceProperty] public string Name { get; }
        [DataSourceProperty] public bool IsEnabled => true;
        [DataSourceProperty] public bool IsResetSupported => _reset != null;
        [DataSourceProperty] public string ResetText => "Reset to Defaults";
        [DataSourceProperty] public MBBindingList<VrOptionGroupVM> Groups { get; }
        [DataSourceProperty] public MBBindingList<VrOptionVM> BaseOptions { get; }

        internal VrOptionGroupVM Group(string name)
        {
            var g = new VrOptionGroupVM(name);
            Groups.Add(g);
            return g;
        }

        internal IEnumerable<VrOptionVM> All()
        {
            foreach (VrOptionGroupVM g in Groups)
                foreach (VrOptionVM o in g.Options)
                    yield return o;
        }

        public void ExecuteResetToDefault() => _reset?.Invoke(this);

        /// <summary>OptionsTabToggle's click command; nothing to cancel here.</summary>
        public void ExecuteCancelProcess()
        {
        }
    }

    internal sealed class VrOptionGroupVM : ViewModel
    {
        public VrOptionGroupVM(string name)
        {
            Name = name;
            Options = new MBBindingList<VrOptionVM>();
        }

        [DataSourceProperty] public string Name { get; }
        [DataSourceProperty] public MBBindingList<VrOptionVM> Options { get; }

        internal VrOptionGroupVM Add(VrOptionVM option)
        {
            Options.Add(option);
            return this;
        }
    }

    /// <summary>
    /// One row. OptionTypeID is the vanilla OptionsItemWidget's: 0 checkbox,
    /// 1 slider, 3 dropdown, 5 button, 4 (an empty slot) is our text-only row.
    /// Every value is a float: a checkbox 0/1, a dropdown its index.
    /// </summary>
    internal sealed class VrOptionVM : ViewModel
    {
        internal const int Bool = 0, Number = 1, Info = 4, Choice = 3, Button = 5;

        internal readonly int Kind;
        internal string Key;                                  // cfg key Reset reads; null = not reset
        internal string Fallback;                             // Reset's value when the default cfg lacks the key (the code default)
        internal Func<string, float> ParseShipped;            // cfg text -> value; null = number
        internal Func<BvrOverlayState, float> Get = s => 0f;
        internal VrOptionSetter Set;
        internal Func<BvrOverlayState, bool> EnabledWhen;
        internal Func<BvrOverlayState, bool> VisibleWhen;
        internal Func<BvrOverlayState, string> TextOf;        // Info rows, and dynamic names
        internal Func<BvrOverlayState, string[]> LabelsOf;    // Choice rows with changing labels
        internal Func<float, string> Format = v => v.ToString("0.00");
        internal float Step;
        internal Action<VrOptionVM, float> Changed;           // the owner: apply and save
        internal Action After;                                // once the change is applied

        private bool _refreshing;
        private string _name;
        private bool _isEnabled = true;
        private bool _isVisible = true;
        private float _value;
        private string _valueText = string.Empty;
        private string[] _labels;

        public VrOptionVM(int kind, string name, string description)
        {
            Kind = kind;
            _name = name;
            Description = description ?? string.Empty;
            if (kind == Choice)
                Selector = new SelectorVM<SelectorItemVM>(0, OnSelect);
        }

        [DataSourceProperty] public int OptionTypeID => Kind;
        [DataSourceProperty] public string Description { get; }
        /// <summary>The right panel's red line under the description (empty = hidden).</summary>
        [DataSourceProperty] public string ExtraInformation { get; internal set; } = string.Empty;
        [DataSourceProperty] public string[] ImageIDs => null;
        [DataSourceProperty] public bool IsInfo => Kind == Info;
        [DataSourceProperty] public bool HasSteps => Step > 0f;
        [DataSourceProperty] public bool IsDiscrete => false;
        [DataSourceProperty] public int DiscreteIncrementInterval => 1;
        [DataSourceProperty] public bool UpdateContinuously => Live;
        [DataSourceProperty] public float Min { get; internal set; }
        [DataSourceProperty] public float Max { get; internal set; } = 1f;
        [DataSourceProperty] public string ActionName { get; internal set; } = string.Empty;
        [DataSourceProperty] public int RowHeight => Kind == Info ? 70 : 50;
        [DataSourceProperty] public SelectorVM<SelectorItemVM> Selector { get; }

        /// <summary>Sliders send every step while dragged, unless the change is
        /// heavy (a resolution rebuild) - then only where they are let go.</summary>
        internal bool Live = true;

        [DataSourceProperty]
        public string Name
        {
            get => _name;
            set { if (value != _name) { _name = value; OnPropertyChangedWithValue(value, nameof(Name)); } }
        }

        [DataSourceProperty]
        public bool IsEnabled
        {
            get => _isEnabled;
            set { if (value != _isEnabled) { _isEnabled = value; OnPropertyChangedWithValue(value, nameof(IsEnabled)); } }
        }

        [DataSourceProperty]
        public bool IsVisible
        {
            get => _isVisible;
            set { if (value != _isVisible) { _isVisible = value; OnPropertyChangedWithValue(value, nameof(IsVisible)); } }
        }

        [DataSourceProperty]
        public float OptionValue
        {
            get => _value;
            set
            {
                if (Math.Abs(value - _value) < 1e-5f)
                    return;
                _value = value;
                OnPropertyChangedWithValue(value, nameof(OptionValue));
                OptionValueAsString = Format(value);
                if (!_refreshing)
                    Changed?.Invoke(this, value);
            }
        }

        [DataSourceProperty]
        public bool OptionValueAsBoolean
        {
            get => _value > 0.5f;
            set
            {
                if (value == OptionValueAsBoolean)
                    return;
                _value = value ? 1f : 0f;
                OnPropertyChangedWithValue(value, nameof(OptionValueAsBoolean));
                if (!_refreshing)
                    Changed?.Invoke(this, _value);
            }
        }

        [DataSourceProperty]
        public string OptionValueAsString
        {
            get => _valueText;
            set { if (value != _valueText) { _valueText = value; OnPropertyChangedWithValue(value, nameof(OptionValueAsString)); } }
        }

        public void ExecuteAction()
        {
            if (Kind == Button && IsEnabled)
                Changed?.Invoke(this, 1f);
        }

        public void ExecuteStepDown() => OptionValue = Math.Max(Min, _value - Step);
        public void ExecuteStepUp() => OptionValue = Math.Min(Max, _value + Step);

        private void OnSelect(SelectorVM<SelectorItemVM> selector)
        {
            if (_refreshing || selector.SelectedIndex < 0)
                return;
            _value = selector.SelectedIndex;
            Changed?.Invoke(this, _value);
        }

        internal VrOptionVM Choices(params string[] labels)
        {
            _labels = labels;
            _refreshing = true;
            Selector.Refresh(labels, 0, OnSelect);
            _refreshing = false;
            return this;
        }

        /// <summary>Shows the game's truth. Never reports back as an edit.</summary>
        internal void Refresh(BvrOverlayState s)
        {
            _refreshing = true;
            try
            {
                IsEnabled = EnabledWhen == null || EnabledWhen(s);
                IsVisible = VisibleWhen == null || VisibleWhen(s);
                if (TextOf != null)
                    Name = TextOf(s) ?? string.Empty;

                float v = Get(s);
                if (Kind == Bool)
                {
                    OptionValueAsBoolean = v > 0.5f;
                }
                else if (Kind == Number)
                {
                    OptionValue = Math.Max(Min, Math.Min(Max, v));
                    OptionValueAsString = Format(_value);
                }
                else if (Kind == Choice)
                {
                    string[] labels = LabelsOf?.Invoke(s);
                    int index = (int)Math.Round(v);
                    if (labels != null && !Same(labels, _labels))
                    {
                        _labels = labels;
                        Selector.Refresh(labels, Math.Max(0, Math.Min(labels.Length - 1, index)), OnSelect);
                    }
                    else if (_labels != null && index >= 0 && index < _labels.Length && Selector.SelectedIndex != index)
                    {
                        Selector.SelectedIndex = index;
                    }
                    _value = index;
                }
            }
            finally
            {
                _refreshing = false;
            }
        }

        private static bool Same(string[] a, string[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }
    }
}
