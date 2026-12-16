using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MahApps.Metro.Controls;
using SpellEditor.Sources.BLP;
using SpellEditor.Sources.Config;
using SpellEditor.Sources.Database;
using SpellEditor.Sources.DBC;

namespace SpellEditor
{
    /// <summary>
    /// Visual + tabular editor for the custom retail-style talent/specialization system
    /// (aaa_custom_spell_tab for spec-card metadata, and the aa_vista_talent_slots view -
    /// backed by aa_talent_slot / aa_specialization / aa_talents - for the talent tree itself).
    ///
    /// aa_vista_talent_slots is a VIEW joining three tables:
    ///   aa_specialization (sp): ID, Class, Specialization, Comment
    ///   aa_talents        (t):  ID, SpellRank1..5, Talent_Type, Comment
    ///   aa_talent_slot    (ts): ID, IDSpec, IDTalent, Specialization_Type, row, column,
    ///                           Requiredspell1..9, Arrow1..9, MinumumRequiredTalents,
    ///                           MinimumRequiredLevel, MinimumSpecificRequired, Comment
    /// A 3-table joined view like this generally isn't directly UPDATE/DELETE-able in MySQL,
    /// so all writes below target the three base tables directly via ts.ID / IDSpec / IDTalent
    /// (read from the view, which is fine to SELECT from).
    /// </summary>
    public partial class TalentTreeEditorWindow : MetroWindow
    {
        private readonly IDatabaseAdapter _adapter; // main spell.dbc connection, kept for potential future cross-referencing - not used for talent CRUD
        private IDatabaseAdapter _talentsAdapter;   // separate connection for aaa_custom_spell_tab / aa_specialization / aa_talents / aa_talent_slot

        private const double CellWidth = 90;
        private const double CellHeight = 90;

        private readonly ObservableCollection<SpecRow> _specs = new ObservableCollection<SpecRow>();
        private readonly ObservableCollection<TalentSlotRow> _talents = new ObservableCollection<TalentSlotRow>();

        private SpecRow _selectedSpec;
        private TalentSlotRow _selectedTalent;
        private int? _pendingNewRow;
        private int? _pendingNewColumn;

        // Caches so hovering/re-rendering doesn't re-query the spell DB for the same ID repeatedly
        private readonly Dictionary<int, string> _spellNameCache = new Dictionary<int, string>();
        private readonly Dictionary<int, ImageSource> _spellIconCache = new Dictionary<int, ImageSource>();
        private readonly Dictionary<string, ImageSource> _backgroundCache = new Dictionary<string, ImageSource>();

        public TalentTreeEditorWindow(IDatabaseAdapter adapter)
        {
            _adapter = adapter;
            InitializeComponent();
            Closed += (s, e) => _talentsAdapter?.Dispose();
        }

        private string SelectedClass => ClassComboBox.SelectedItem as string;

        private void _Loaded(object sender, RoutedEventArgs e)
        {
            // Pre-fill from the last-used talents connection, if any; otherwise default the
            // host/port/user to the main spell.dbc connection's as a convenience (same server,
            // different database, is the common case) without assuming the database name.
            TalentsHostTextBox.Text = string.IsNullOrEmpty(Config.TalentsHost) ? Config.Host : Config.TalentsHost;
            TalentsPortTextBox.Text = string.IsNullOrEmpty(Config.TalentsPort) ? Config.Port : Config.TalentsPort;
            TalentsUserTextBox.Text = string.IsNullOrEmpty(Config.TalentsUser) ? Config.User : Config.TalentsUser;
            TalentsPassBox.Password = string.IsNullOrEmpty(Config.TalentsPass) ? Config.Pass : Config.TalentsPass;
            TalentsDatabaseTextBox.Text = Config.TalentsDatabase;

            ClassComboBox.ItemsSource = new[]
            {
                "WARRIOR", "PALADIN", "HUNTER", "ROGUE", "PRIEST",
                "DEATHKNIGHT", "SHAMAN", "MAGE", "WARLOCK", "DRUID"
            };
            ClassComboBox.SelectedIndex = 0;

            if (!string.IsNullOrEmpty(TalentsDatabaseTextBox.Text))
                ConnectTalents();
        }

        private void ConnectTalentsButton_Click(object sender, RoutedEventArgs e) => ConnectTalents();

        private void ConnectTalents()
        {
            if (string.IsNullOrWhiteSpace(TalentsDatabaseTextBox.Text))
            {
                ShowError("Cannot connect", new Exception("Enter a database name for the talents connection first."));
                return;
            }

            try
            {
                _talentsAdapter?.Dispose();
                _talentsAdapter = new MySQL(
                    TalentsHostTextBox.Text.Trim(),
                    TalentsPortTextBox.Text.Trim(),
                    TalentsUserTextBox.Text.Trim(),
                    TalentsPassBox.Password,
                    TalentsDatabaseTextBox.Text.Trim());

                Config.TalentsHost = TalentsHostTextBox.Text.Trim();
                Config.TalentsPort = TalentsPortTextBox.Text.Trim();
                Config.TalentsUser = TalentsUserTextBox.Text.Trim();
                Config.TalentsPass = TalentsPassBox.Password;
                Config.TalentsDatabase = TalentsDatabaseTextBox.Text.Trim();

                TalentsConnectionStatus.Text = "Connected to " + TalentsDatabaseTextBox.Text.Trim();
                TalentsConnectionStatus.Foreground = Brushes.LightGreen;

                LoadClass();
            }
            catch (Exception ex)
            {
                _talentsAdapter = null;
                TalentsConnectionStatus.Text = "Not connected";
                TalentsConnectionStatus.Foreground = Brushes.Gray;
                ShowError("Failed to connect to the talents database", ex);
            }
        }

        #region Loading

        private void ReloadButton_Click(object sender, RoutedEventArgs e) => LoadClass();

        private void ClassComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadClass();

        private void LoadClass()
        {
            if (string.IsNullOrEmpty(SelectedClass) || _talentsAdapter == null)
                return;

            try
            {
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to load specializations", ex);
            }
        }

        private void LoadSpecs()
        {
            _specs.Clear();
            var table = _talentsAdapter.Query(
                "SELECT Class, Id, Name, TP, MaxActiveSpells, Icon, Background, SpecSpell, Description, " +
                "Spell1, Spell2, Spell3, Spell4, Spell5, Spell6, Role1, Role2, Stat, " +
                "BackgroundContentRight, BackgroundContentBottom, BackgroundVisibleWidth " +
                $"FROM `aaa_custom_spell_tab` WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' ORDER BY Id;");

            foreach (DataRow row in table.Rows)
                _specs.Add(SpecRow.FromDataRow(row));

            var affinities = _talentsAdapter.Query(
                $"SELECT * FROM `aa_affinity` WHERE Class = '{Esc(SelectedClass)}' ORDER BY SortOrder, ID;");
            foreach (DataRow row in affinities.Rows)
                _specs.Add(new SpecRow
                {
                    SampleSpells = new[] { "Spell1", "Spell2", "Spell3" }.Select(c => Convert.ToInt32(row[c])).ToArray(),
                    Crop = new[] { "BackgroundContentRight", "BackgroundContentBottom", "BackgroundVisibleWidth" }
                        .Select(c => Math.Round(Convert.ToDouble(row[c]), 4)).ToArray(),
                    AllowedSpecs = string.Join(",", _talentsAdapter.Query(
                        $"SELECT Specialization FROM `aa_affinity_spec` WHERE IDAffinity = {Convert.ToInt32(row["ID"])} ORDER BY Specialization;")
                        .Rows.Cast<DataRow>().Select(r => r["Specialization"].ToString())),
                    IsAffinity = true, Id = Convert.ToInt32(row["ID"]), Name = row["Name"].ToString(),
                    AffinitySpell = Convert.ToInt32(row["AffinitySpell"]), Icon = row["Icon"].ToString(),
                    Background = row["Background"].ToString(), Description = row["Description"].ToString(),
                    MinimumLevel = Convert.ToInt32(row["MinimumLevel"]), SortOrder = Convert.ToInt32(row["SortOrder"])
                });

            SpecListBox.ItemsSource = null;
            SpecListBox.ItemsSource = _specs;

            if (_specs.Count > 0)
                SpecListBox.SelectedIndex = 0;
            else
            {
                _selectedSpec = null;
                RenderSpecEditor();
                _talents.Clear();
                RenderTreeCanvas();
            }
        }

        private void SpecListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedSpec = SpecListBox.SelectedItem as SpecRow;
            RenderSpecEditor();
            LoadTalentsForSpec();
        }

        private void LoadTalentsForSpec()
        {
            _talents.Clear();
            _selectedTalent = null;
            _pendingNewRow = null;
            _pendingNewColumn = null;
            RenderTalentEditor();
            UpdateNewTalentPreview();

            if (_selectedSpec == null || _talentsAdapter == null)
            {
                RenderTreeCanvas();
                return;
            }

            try
            {
                // Reading from the view is fine - only writes need to target the base tables.
                // "Specialization" here is the per-class spec number (1, 2, 3...), the same
                // convention aaa_custom_spell_tab.Id uses - the two aren't foreign-keyed to
                // each other, just kept in sync by convention.
                var table = _talentsAdapter.Query(_selectedSpec.IsAffinity ? AffinityTreeQuery() :
                    "SELECT SlotID, IDSpec, IDTalent, Class, Specialization, " +
                    "SpellRank1, SpellRank2, SpellRank3, SpellRank4, SpellRank5, Talent_Type, " +
                    "Specialization_Type, `row`, `column`, " +
                    "Requiredspell1, Requiredspell2, Requiredspell3, Requiredspell4, Requiredspell5, " +
                    "Requiredspell6, Requiredspell7, Requiredspell8, Requiredspell9, " +
                    "Arrow1, Arrow2, Arrow3, Arrow4, Arrow5, Arrow6, Arrow7, Arrow8, Arrow9, " +
                    "MinumumRequiredTalents, MinimumRequiredLevel, MinimumSpecificRequired, " +
                    "Slot_Comment, Talent_Comment " +
                    $"FROM `aa_vista_talent_slots` " +
                    $"WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' AND Specialization = {_selectedSpec.Id};");

                foreach (DataRow row in table.Rows)
                    _talents.Add(TalentSlotRow.FromDataRow(row));
            }
            catch (Exception ex)
            {
                ShowError("Failed to load talents", ex);
            }

            RenderTreeCanvas();
        }

        /// <summary>Finds the aa_specialization row for the current Class + spec number, creating
        /// one if it doesn't exist yet, and returns its ID (aa_talent_slot.IDSpec).</summary>
        private int FindOrCreateSpecializationId()
        {
            var existing = _talentsAdapter.QuerySingleValue(
                $"SELECT ID FROM `aa_specialization` WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' " +
                $"AND Specialization = {_selectedSpec.Id};");
            if (existing != null && existing != DBNull.Value)
                return Convert.ToInt32(existing);

            _talentsAdapter.Execute(
                $"INSERT INTO `aa_specialization` (Class, Specialization, Comment) VALUES " +
                $"('{_talentsAdapter.EscapeString(SelectedClass)}', {_selectedSpec.Id}, '');");
            return Convert.ToInt32(_talentsAdapter.QuerySingleValue("SELECT LAST_INSERT_ID();"));
        }

        #endregion

        #region Tree canvas rendering

        private void RenderTreeCanvas()
        {
            TreeCanvas.Children.Clear();

            // Even with zero talents yet (a brand new spec), still show a base grid of empty,
            // clickable tiles so a talent tree can be started from scratch.
            var maxRow = _talents.Count == 0 ? 5 : Math.Max(5, _talents.Max(t => t.Row));
            var minCol = _selectedSpec?.IsAffinity == true ? 12 : 3; // affinity trees live in columns 10-14
            var maxCol = _talents.Count == 0 ? minCol : Math.Max(minCol, _talents.Max(t => t.Column));
            // A little extra room beyond the current content so there's always somewhere to grow into
            var gridMaxRow = maxRow + 2;
            var gridMaxCol = maxCol + 2;

            TreeCanvas.Width = Math.Max(900, (gridMaxCol + 2) * CellWidth);
            TreeCanvas.Height = Math.Max(900, (gridMaxRow + 2) * CellHeight);

            // Background art, cropped exactly the way TalentsClient.lua's ApplyCroppedBackground
            // crops it for the in-game spec card (source path + crop fractions both come from
            // aaa_custom_spell_tab, same as the client reads them).
            if (_selectedSpec != null)
            {
                var background = GetCroppedBackgroundImage(_selectedSpec);
                if (background != null)
                {
                    var bgImage = new Image
                    {
                        Source = background,
                        Width = TreeCanvas.Width,
                        Height = TreeCanvas.Height,
                        Stretch = Stretch.UniformToFill,
                        Opacity = 0.45
                    };
                    Canvas.SetLeft(bgImage, 0);
                    Canvas.SetTop(bgImage, 0);
                    TreeCanvas.Children.Add(bgImage);
                }
            }

            // Draw arrows first so talent boxes sit on top of them. Each Arrow1-9 string on a
            // slot encodes a direction + distance to another slot using N/S/E/W letters - each
            // letter is one full grid step, and the net displacement is just the sum of them
            // (so "SW" = 1 down + 1 left, "SSW" = 2 down + 1 left, etc). Requiredspell1-9 lines
            // up positionally with Arrow1-9 (interleaved in the real table), but the arrow's
            // direction/target is purely geometric - it doesn't matter here whether another
            // slot actually exists at the computed destination.
            foreach (var talent in _talents)
            {
                foreach (var arrow in talent.Arrow)
                {
                    if (TryGetArrowOffset(arrow, out var rowDelta, out var colDelta))
                    {
                        DrawArrow(talent.Row, talent.Column, talent.Row + rowDelta, talent.Column + colDelta);
                    }
                }
            }

            // Empty tiles - one per unoccupied cell in the grid, clickable to start a new talent there
            var occupied = new HashSet<string>(_talents.Select(t => t.Row + "_" + t.Column));
            for (int row = 0; row <= gridMaxRow; row++)
            {
                for (int col = 0; col <= gridMaxCol; col++)
                {
                    if (!occupied.Contains(row + "_" + col))
                    {
                        var tile = BuildEmptyTile(row, col);
                        Canvas.SetLeft(tile, col * CellWidth);
                        Canvas.SetTop(tile, row * CellHeight);
                        TreeCanvas.Children.Add(tile);
                    }
                }
            }

            foreach (var talent in _talents)
            {
                var box = BuildTalentBox(talent);
                Canvas.SetLeft(box, talent.Column * CellWidth);
                Canvas.SetTop(box, talent.Row * CellHeight);
                TreeCanvas.Children.Add(box);
            }
        }

        /// <summary>Decodes an Arrow string (e.g. "N", "SW", "SSW") into a net (rowDelta, colDelta)
        /// grid offset. Returns false for empty/"0"/no-direction-letters values (no arrow).</summary>
        private static bool TryGetArrowOffset(string arrow, out int rowDelta, out int colDelta)
        {
            rowDelta = 0;
            colDelta = 0;
            if (string.IsNullOrWhiteSpace(arrow) || arrow.Trim() == "0")
                return false;

            foreach (var c in arrow.ToUpperInvariant())
            {
                switch (c)
                {
                    case 'N': rowDelta -= 1; break;
                    case 'S': rowDelta += 1; break;
                    case 'E': colDelta += 1; break;
                    case 'W': colDelta -= 1; break;
                        // any other character (spaces, punctuation) is ignored
                }
            }

            return rowDelta != 0 || colDelta != 0;
        }

        private void DrawArrow(int fromRow, int fromCol, int toRow, int toCol)
        {
            var line = new Line
            {
                X1 = fromCol * CellWidth + CellWidth / 2,
                Y1 = fromRow * CellHeight + CellHeight / 2,
                X2 = toCol * CellWidth + CellWidth / 2,
                Y2 = toRow * CellHeight + CellHeight / 2,
                Stroke = Brushes.Goldenrod,
                StrokeThickness = 2,
                Opacity = 0.75
            };
            TreeCanvas.Children.Add(line);
        }

        private Border BuildTalentBox(TalentSlotRow talent)
        {
            var isSelected = talent == _selectedTalent;

            var border = new Border
            {
                Width = CellWidth - 14,
                Height = CellHeight - 14,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(isSelected ? 3 : 1),
                BorderBrush = isSelected ? Brushes.Gold : Brushes.Gray,
                Background = new SolidColorBrush(ColorForTalentType(talent.TalentType)),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = talent,
                ToolTip = BuildTalentTooltip(talent)
            };

            var stack = new StackPanel { Margin = new Thickness(4), VerticalAlignment = VerticalAlignment.Center };

            if (ShowIconsCheckBox.IsChecked == true)
            {
                var iconRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                var isChoice = string.Equals(talent.TalentType, "choice", StringComparison.OrdinalIgnoreCase);
                // Choice nodes show all their options side by side; anything else (rank/passive/spell)
                // only shows the icon for the first rank.
                var iconSpellIds = isChoice
                    ? new[] { talent.SpellRank1, talent.SpellRank2, talent.SpellRank3, talent.SpellRank4, talent.SpellRank5 }.Where(id => id > 0)
                    : new[] { talent.SpellRank1 }.Where(id => id > 0);

                foreach (var spellId in iconSpellIds)
                {
                    var icon = GetSpellIcon(spellId);
                    if (icon != null)
                    {
                        iconRow.Children.Add(new Image { Source = icon, Width = 24, Height = 24, Margin = new Thickness(1) });
                    }
                }
                if (iconRow.Children.Count > 0)
                    stack.Children.Add(iconRow);
            }

            stack.Children.Add(new TextBlock
            {
                Text = talent.TalentType,
                FontSize = 9,
                Foreground = Brushes.LightGray,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(talent.SlotComment) ? talent.SpellRank1.ToString(CultureInfo.InvariantCulture) : talent.SlotComment,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            border.Child = stack;

            border.MouseLeftButtonUp += (s, e) =>
            {
                _selectedTalent = talent;
                _pendingNewRow = null;
                _pendingNewColumn = null;
                RenderTalentEditor();
                UpdateNewTalentPreview();
                RenderTreeCanvas();
            };

            return border;
        }

        /// <summary>Tooltip text: the spell ID(s) this slot provides (i.e. what another slot's
        /// Requiredspell1-9 would reference to depend on this one) plus each one's resolved name.</summary>
        private string BuildTalentTooltip(TalentSlotRow talent)
        {
            var lines = new List<string> { $"Slot ID: {talent.SlotID}", $"Talent ID: {talent.IDTalent}" };
            var spellIds = new[] { talent.SpellRank1, talent.SpellRank2, talent.SpellRank3, talent.SpellRank4, talent.SpellRank5 }
                .Where(id => id > 0).ToList();

            if (spellIds.Count == 0)
            {
                lines.Add("No spells assigned.");
            }
            else
            {
                foreach (var spellId in spellIds)
                {
                    lines.Add($"{spellId} - {GetSpellName(spellId)}");
                }
            }

            return string.Join("\n", lines);
        }

        private void ShowIconsCheckBox_Changed(object sender, RoutedEventArgs e) => RenderTreeCanvas();

        /// <summary>An empty, clickable grid cell - selecting one previews the row/column and the
        /// next available Slot ID / Talent ID, as a shortcut for creating a new talent there.</summary>
        private Border BuildEmptyTile(int row, int col)
        {
            var isPending = _pendingNewRow == row && _pendingNewColumn == col;

            var border = new Border
            {
                Width = CellWidth - 14,
                Height = CellHeight - 14,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(isPending ? 2 : 1),
                BorderBrush = isPending ? Brushes.Gold : Brushes.DimGray,
                Background = isPending ? new SolidColorBrush(Color.FromArgb(60, 255, 215, 0)) : Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            var plus = new TextBlock
            {
                Text = "+",
                FontSize = 18,
                Foreground = isPending ? Brushes.Gold : Brushes.DimGray,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            border.Child = plus;

            border.MouseLeftButtonUp += (s, e) => SelectEmptyTile(row, col);

            return border;
        }

        private void SelectEmptyTile(int row, int col)
        {
            _pendingNewRow = row;
            _pendingNewColumn = col;
            // Selecting an empty tile is a distinct action from editing an existing talent
            _selectedTalent = null;
            RenderTalentEditor();
            UpdateNewTalentPreview();
            RenderTreeCanvas();
        }

        private void UpdateNewTalentPreview()
        {
            if (_pendingNewRow == null || _pendingNewColumn == null || _talentsAdapter == null)
            {
                NewTalentPreviewText.Visibility = Visibility.Collapsed;
                CreateTalentHereButton.Visibility = Visibility.Collapsed;
                return;
            }

            var nextSlotId = "?";
            var nextTalentId = "?";
            try
            {
                var slotVal = _talentsAdapter.QuerySingleValue("SELECT IFNULL(MAX(ID), 0) + 1 FROM `aa_talent_slot`;");
                var talentVal = _talentsAdapter.QuerySingleValue("SELECT IFNULL(MAX(ID), 0) + 1 FROM `aa_talents`;");
                if (slotVal != null && slotVal != DBNull.Value) nextSlotId = slotVal.ToString();
                if (talentVal != null && talentVal != DBNull.Value) nextTalentId = talentVal.ToString();
            }
            catch
            {
                // preview only - if this fails just show "?" rather than blocking anything
            }

            NewTalentPreviewText.Text =
                $"New talent at Row {_pendingNewRow}, Column {_pendingNewColumn}  -  next Slot ID: ~{nextSlotId}, next Talent ID: ~{nextTalentId}";
            NewTalentPreviewText.Visibility = Visibility.Visible;
            CreateTalentHereButton.Visibility = Visibility.Visible;
        }

        private void CreateTalentHereButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSpec == null || _talentsAdapter == null || _pendingNewRow == null || _pendingNewColumn == null)
                return;

            try
            {
                InsertTalent(_pendingNewRow.Value, _pendingNewColumn.Value);

                _pendingNewRow = null;
                _pendingNewColumn = null;
                LoadTalentsForSpec();
            }
            catch (Exception ex)
            {
                ShowError("Failed to create talent", ex);
            }
        }

        private static Color ColorForTalentType(string talentType)
        {
            switch ((talentType ?? "").ToLowerInvariant())
            {
                case "choice": return Color.FromRgb(0x6A, 0x3D, 0x9A);
                case "rank": return Color.FromRgb(0x2E, 0x6B, 0x9E);
                case "passive": return Color.FromRgb(0x3B, 0x7A, 0x3B);
                case "spell": return Color.FromRgb(0x9E, 0x7A, 0x2E);
                default: return Color.FromRgb(0x55, 0x55, 0x55);
            }
        }

        #endregion

        #region Specialization editor (aaa_custom_spell_tab - spec CARD metadata, not aa_specialization)

        private void RenderSpecEditor()
        {
            SpecEditorPanel.Children.Clear();
            DeleteSpecButton.IsEnabled = _selectedSpec != null;

            if (_selectedSpec == null)
            {
                SpecEditorPanel.Children.Add(new TextBlock
                {
                    Text = "No specialization selected.",
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            var s = _selectedSpec;
            if (s.IsAffinity)
            {
                RenderAffinityEditor(s);
                return;
            }
            SpecEditorPanel.Children.Add(new TextBlock { Text = $"Id: {s.Id}", Foreground = Brushes.Silver });
            AddField(SpecEditorPanel, "Name", () => s.Name, v => s.Name = v);
            AddField(SpecEditorPanel, "Icon", () => s.Icon, v => s.Icon = v);
            AddField(SpecEditorPanel, "Background", () => s.Background, v => s.Background = v);
            AddField(SpecEditorPanel, "SpecSpell", () => s.SpecSpell.ToString(), v => s.SpecSpell = ParseInt(v, s.SpecSpell));
            AddField(SpecEditorPanel, "Description", () => s.Description, v => s.Description = v, multiline: true);
            AddField(SpecEditorPanel, "Spell1", () => s.Spell1.ToString(), v => s.Spell1 = ParseInt(v, s.Spell1));
            AddField(SpecEditorPanel, "Spell2", () => s.Spell2.ToString(), v => s.Spell2 = ParseInt(v, s.Spell2));
            AddField(SpecEditorPanel, "Spell3", () => s.Spell3.ToString(), v => s.Spell3 = ParseInt(v, s.Spell3));
            AddField(SpecEditorPanel, "Spell4", () => s.Spell4.ToString(), v => s.Spell4 = ParseInt(v, s.Spell4));
            AddField(SpecEditorPanel, "Spell5", () => s.Spell5.ToString(), v => s.Spell5 = ParseInt(v, s.Spell5));
            AddField(SpecEditorPanel, "Spell6", () => s.Spell6.ToString(), v => s.Spell6 = ParseInt(v, s.Spell6));
            AddField(SpecEditorPanel, "Role1 (0=none 1=DPS 2=Tank 3=Heal)", () => s.Role1.ToString(), v => s.Role1 = ParseInt(v, s.Role1));
            AddField(SpecEditorPanel, "Role2", () => s.Role2.ToString(), v => s.Role2 = ParseInt(v, s.Role2));
            AddField(SpecEditorPanel, "Stat", () => s.Stat, v => s.Stat = v);
            AddField(SpecEditorPanel, "BackgroundContentRight", () => s.BackgroundContentRight.ToString(CultureInfo.InvariantCulture), v => s.BackgroundContentRight = ParseFloat(v, s.BackgroundContentRight));
            AddField(SpecEditorPanel, "BackgroundContentBottom", () => s.BackgroundContentBottom.ToString(CultureInfo.InvariantCulture), v => s.BackgroundContentBottom = ParseFloat(v, s.BackgroundContentBottom));
            AddField(SpecEditorPanel, "BackgroundVisibleWidth", () => s.BackgroundVisibleWidth.ToString(CultureInfo.InvariantCulture), v => s.BackgroundVisibleWidth = ParseFloat(v, s.BackgroundVisibleWidth));

            var saveButton = new Button { Content = "Save Specialization", Margin = new Thickness(0, 8, 0, 4) };
            saveButton.Click += (s2, e2) => SaveSpec(s);
            SpecEditorPanel.Children.Add(saveButton);

            var previewButton = new Button { Content = "Preview Card (In-Game Look)" };
            previewButton.Click += (s2, e2) => ShowSpecCardPreview(s);
            SpecEditorPanel.Children.Add(previewButton);
        }

        /// <summary>Renders a mockup of the specialization card the way it looks in-game
        /// (TalentsClient.lua's createSpecCard): cropped background art, icon, name, roles,
        /// stat, description, up to 3 sample-ability icons, and a static "Activate" button.
        /// This is a preview, not a pixel-perfect clone of the client's exact fonts/spacing.</summary>
        private void ShowSpecCardPreview(SpecRow spec)
        {
            const double cardWidth = 300;
            const double cardHeight = 620;

            var cardCanvas = new Canvas { Width = cardWidth, Height = cardHeight, ClipToBounds = true };

            var background = GetCroppedBackgroundImage(spec);
            if (background != null)
            {
                cardCanvas.Children.Add(new Image
                {
                    Source = background,
                    Width = cardWidth,
                    Height = cardHeight,
                    Stretch = Stretch.Fill
                });
            }
            else
            {
                cardCanvas.Children.Add(new Border { Width = cardWidth, Height = cardHeight, Background = Brushes.DarkSlateGray });
                cardCanvas.Children.Add(new TextBlock
                {
                    Text = "(background art not found:\n" + spec.Background + ")",
                    Foreground = Brushes.OrangeRed,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Width = cardWidth - 20,
                    Margin = new Thickness(10, 260, 10, 0)
                });
            }

            // Dark shade for legibility, same purpose as the client's overlay
            cardCanvas.Children.Add(new Border
            {
                Width = cardWidth,
                Height = cardHeight,
                Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0))
            });

            var icon = GetIconByName(spec.Icon);
            if (icon != null)
            {
                var iconImg = new Image { Source = icon, Width = 64, Height = 64 };
                Canvas.SetLeft(iconImg, cardWidth / 2 - 32);
                Canvas.SetTop(iconImg, 20);
                cardCanvas.Children.Add(iconImg);
            }

            var nameText = new TextBlock
            {
                Text = spec.Name,
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                Width = cardWidth,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetTop(nameText, 95);
            cardCanvas.Children.Add(nameText);

            double roleX = cardWidth / 2 - 28;
            const double roleY = 138;
            foreach (var role in new[] { spec.Role1, spec.Role2 })
            {
                var roleIcon = GetRoleIcon(role);
                if (roleIcon != null)
                {
                    var roleImg = new Image { Source = roleIcon, Width = 26, Height = 26 };
                    Canvas.SetLeft(roleImg, roleX);
                    Canvas.SetTop(roleImg, roleY);
                    cardCanvas.Children.Add(roleImg);
                    roleX += 32;
                }
            }

            var statText = new TextBlock
            {
                Text = string.IsNullOrEmpty(spec.Stat) ? "" : "Stat: " + spec.Stat,
                FontSize = 14,
                Foreground = Brushes.White,
                Width = cardWidth,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetTop(statText, 172);
            cardCanvas.Children.Add(statText);

            var descText = new TextBlock
            {
                Text = spec.Description,
                FontSize = 13,
                Foreground = Brushes.White,
                Width = cardWidth - 30,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(descText, 15);
            Canvas.SetTop(descText, 200);
            cardCanvas.Children.Add(descText);

            var sampleSpellIds = new[] { spec.Spell1, spec.Spell2, spec.Spell3 }.Where(id => id > 0).ToList();
            var totalWidth = sampleSpellIds.Count * 48;
            var startX = cardWidth / 2 - totalWidth / 2.0;
            for (int i = 0; i < sampleSpellIds.Count; i++)
            {
                var spellIcon = GetSpellIcon(sampleSpellIds[i]);
                if (spellIcon != null)
                {
                    var spellImg = new Image { Source = spellIcon, Width = 40, Height = 40 };
                    Canvas.SetLeft(spellImg, startX + i * 48);
                    Canvas.SetTop(spellImg, cardHeight - 95);
                    cardCanvas.Children.Add(spellImg);
                }
            }

            var activateButton = new Border
            {
                Width = 150,
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(0x8B, 0x1A, 0x1A)),
                CornerRadius = new CornerRadius(4),
                Child = new TextBlock
                {
                    Text = "Activate",
                    Foreground = Brushes.Gold,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(activateButton, cardWidth / 2 - 75);
            Canvas.SetTop(activateButton, cardHeight - 40);
            cardCanvas.Children.Add(activateButton);

            var previewWindow = new Window
            {
                Title = "Specialization Card Preview - " + spec.Name,
                Width = cardWidth + 40,
                Height = cardHeight + 70,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = Brushes.Black,
                Content = new Border
                {
                    Child = cardCanvas,
                    BorderBrush = Brushes.Gray,
                    BorderThickness = new Thickness(2),
                    Margin = new Thickness(10)
                }
            };
            previewWindow.Show();
        }

        private void SaveSpec(SpecRow s)
        {
            if (s.IsAffinity) { SaveAffinity(s); return; }
            try
            {
                var sql =
                    "UPDATE `aaa_custom_spell_tab` SET " +
                    $"Name = '{_talentsAdapter.EscapeString(s.Name)}', " +
                    $"Icon = '{_talentsAdapter.EscapeString(s.Icon)}', " +
                    $"Background = '{_talentsAdapter.EscapeString(s.Background)}', " +
                    $"SpecSpell = {s.SpecSpell}, " +
                    $"Description = '{_talentsAdapter.EscapeString(s.Description)}', " +
                    $"Spell1 = {s.Spell1}, Spell2 = {s.Spell2}, Spell3 = {s.Spell3}, " +
                    $"Spell4 = {s.Spell4}, Spell5 = {s.Spell5}, Spell6 = {s.Spell6}, " +
                    $"Role1 = {s.Role1}, Role2 = {s.Role2}, " +
                    $"Stat = '{_talentsAdapter.EscapeString(s.Stat)}', " +
                    $"BackgroundContentRight = {s.BackgroundContentRight.ToString(CultureInfo.InvariantCulture)}, " +
                    $"BackgroundContentBottom = {s.BackgroundContentBottom.ToString(CultureInfo.InvariantCulture)}, " +
                    $"BackgroundVisibleWidth = {s.BackgroundVisibleWidth.ToString(CultureInfo.InvariantCulture)} " +
                    $"WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' AND Id = {s.Id};";
                _talentsAdapter.Execute(sql);
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to save specialization", ex);
            }
        }

        private void AddSpecButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(SelectedClass) || _talentsAdapter == null) return;

            try
            {
                var nextId = _specs.Where(x => !x.IsAffinity).Select(x => x.Id).DefaultIfEmpty(0).Max() + 1;
                if (nextId > 10) throw new Exception("The client supports at most 10 specializations per class.");
                _talentsAdapter.Execute(
                    $"INSERT INTO `aaa_custom_spell_tab` " +
                    "(Class, Id, Name, TP, MaxActiveSpells, Icon, Background, SpecSpell, Description, " +
                    "Spell1, Spell2, Spell3, Spell4, Spell5, Spell6, Role1, Role2, Stat) VALUES (" +
                    $"'{_talentsAdapter.EscapeString(SelectedClass)}', {nextId}, 'New Spec', 0, 1, '', '', 0, ''," +
                    " 0, 0, 0, 0, 0, 0, 0, 0, '');");
                // talent trees (and affinity trees) need this row
                _talentsAdapter.Execute(
                    "INSERT IGNORE INTO `aa_specialization` (Class, Specialization, Comment) VALUES " +
                    $"('{Esc(SelectedClass)}', {nextId}, 'New Spec');");
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to create specialization", ex);
            }
        }

        private void DeleteSpecButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSpec == null) return;
            if (!_selectedSpec.IsAffinity && _specs.Any(x => !x.IsAffinity && x.Id > _selectedSpec.Id))
            {
                ShowError("Cannot delete", new Exception("Specialization ids must have no gaps: delete the highest one first."));
                return;
            }
            if (MessageBox.Show(this, $"Delete '{_selectedSpec.Name}' and its talent tree? This cannot be undone.",
                    "Confirm delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            try
            {
                // remember which affinities were restricted to this spec only: without rows they would open to all
                var orphaned = _specs.Where(x => !_selectedSpec.IsAffinity && x.IsAffinity && x.AllowedSpecs == _selectedSpec.Id.ToString()).ToList();
                if (orphaned.Count > 0)
                    throw new Exception($"'{orphaned[0].Name}' is restricted to this specialization only. Change that first.");
                if (!_selectedSpec.IsAffinity)
                {
                    var mine = "FROM `aa_glyph_spec` r JOIN `aa_glyph` g ON g.ID = r.IDGlyph " +
                        $"WHERE g.Class = '{Esc(SelectedClass)}' AND r.Specialization = {_selectedSpec.Id}";
                    var only = _talentsAdapter.QuerySingleValue(
                        $"SELECT COUNT(*) {mine} AND (SELECT COUNT(*) FROM `aa_glyph_spec` x WHERE x.IDGlyph = r.IDGlyph) = 1;");
                    if (Num(only) > 0) throw new Exception("A glyph is restricted to this specialization only. Change that first.");
                }

                foreach (var t in _talents.ToList())
                    DeleteSlot(t);
                if (_selectedSpec.IsAffinity)
                {
                    _talentsAdapter.Execute($"DELETE FROM `aa_affinity` WHERE ID = {_selectedSpec.Id};");
                    LoadSpecs();
                    return;
                }
                _talentsAdapter.Execute(
                    "DELETE r FROM `aa_glyph_spec` r JOIN `aa_glyph` g ON g.ID = r.IDGlyph " +
                    $"WHERE g.Class = '{Esc(SelectedClass)}' AND r.Specialization = {_selectedSpec.Id};");
                _talentsAdapter.Execute(
                    "DELETE r FROM `aa_affinity_spec` r JOIN `aa_affinity` a ON a.ID = r.IDAffinity " +
                    $"WHERE a.Class = '{Esc(SelectedClass)}' AND r.Specialization = {_selectedSpec.Id};");
                _talentsAdapter.Execute(
                    "DELETE o FROM `aa_affinity_slot_override` o JOIN `aa_affinity_talent_slot` s ON s.ID = o.IDSlot " +
                    "JOIN `aa_affinity` a ON a.ID = s.IDAffinity " +
                    $"WHERE a.Class = '{Esc(SelectedClass)}' AND o.Specialization = {_selectedSpec.Id};");
                _talentsAdapter.Execute(
                    $"DELETE FROM `aa_specialization` WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' " +
                    $"AND Specialization = {_selectedSpec.Id};");
                _talentsAdapter.Execute(
                    $"DELETE FROM `aaa_custom_spell_tab` WHERE Class = '{_talentsAdapter.EscapeString(SelectedClass)}' " +
                    $"AND Id = {_selectedSpec.Id};");
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to delete specialization", ex);
            }
        }

        #endregion

        #region Talent slot editor (aa_talent_slot + aa_talents, read via the aa_vista_talent_slots view)

        private void RenderTalentEditor()
        {
            TalentEditorPanel.Children.Clear();
            DeleteTalentButton.IsEnabled = _selectedTalent != null;

            if (_selectedTalent == null)
            {
                TalentEditorPanel.Children.Add(new TextBlock
                {
                    Text = "Click a talent on the tree to edit it.",
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            var t = _selectedTalent;
            TalentEditorPanel.Children.Add(new TextBlock
            {
                Text = $"Slot ID: {t.SlotID}   |   Talent ID: {t.IDTalent}",
                Margin = new Thickness(0, 0, 0, 6),
                FontSize = 11,
                FontStyle = FontStyles.Italic,
                Foreground = Brushes.Silver
            });
            AddField(TalentEditorPanel, "Comment (talent slot label)", () => t.SlotComment, v => t.SlotComment = v);
            AddField(TalentEditorPanel, "Talent Comment (talent definition label)", () => t.TalentComment, v => t.TalentComment = v);
            AddField(TalentEditorPanel, "SpellRank1", () => t.SpellRank1.ToString(), v => t.SpellRank1 = ParseInt(v, t.SpellRank1));
            AddField(TalentEditorPanel, "SpellRank2 (choice option / rank 2)", () => t.SpellRank2.ToString(), v => t.SpellRank2 = ParseInt(v, t.SpellRank2));
            AddField(TalentEditorPanel, "SpellRank3", () => t.SpellRank3.ToString(), v => t.SpellRank3 = ParseInt(v, t.SpellRank3));
            AddField(TalentEditorPanel, "SpellRank4", () => t.SpellRank4.ToString(), v => t.SpellRank4 = ParseInt(v, t.SpellRank4));
            AddField(TalentEditorPanel, "SpellRank5", () => t.SpellRank5.ToString(), v => t.SpellRank5 = ParseInt(v, t.SpellRank5));
            AddField(TalentEditorPanel, "Talent_Type (rank/choice/passive/...)", () => t.TalentType, v => t.TalentType = v);
            if (!_selectedSpec.IsAffinity)
                AddField(TalentEditorPanel, "Specialization_Type (class / spec / BS / free)", () => t.SpecializationType, v => t.SpecializationType = v);
            AddField(TalentEditorPanel, "Row", () => t.Row.ToString(), v => t.Row = ParseInt(v, t.Row));
            AddField(TalentEditorPanel, "Column", () => t.Column.ToString(), v => t.Column = ParseInt(v, t.Column));
            for (int i = 0; i < 9; i++)
            {
                var idx = i;
                AddField(TalentEditorPanel, $"Requiredspell{idx + 1} (a Talent ID, not a spell)", () => t.RequiredSpell[idx].ToString(), v => t.RequiredSpell[idx] = ParseInt(v, t.RequiredSpell[idx]));
            }
            for (int i = 0; i < 9; i++)
            {
                var idx = i;
                AddField(TalentEditorPanel, $"Arrow{idx + 1}", () => t.Arrow[idx], v => t.Arrow[idx] = v);
            }
            AddField(TalentEditorPanel, "MinumumRequiredTalents", () => t.MinReqTal.ToString(), v => t.MinReqTal = ParseInt(v, t.MinReqTal));
            AddField(TalentEditorPanel, "MinimumRequiredLevel", () => t.MinReqLvl.ToString(), v => t.MinReqLvl = ParseInt(v, t.MinReqLvl));
            AddField(TalentEditorPanel, "MinimumSpecificRequired", () => t.MinReqSpe.ToString(), v => t.MinReqSpe = ParseInt(v, t.MinReqSpe));
            var overrides = _selectedSpec.IsAffinity ? AddOverrideFields(t) : null;

            var saveButton = new Button { Content = "Save Talent", Margin = new Thickness(0, 8, 0, 0) };
            saveButton.Click += (s2, e2) => SaveTalent(t, overrides);
            TalentEditorPanel.Children.Add(saveButton);
        }

        private void SaveTalent(TalentSlotRow t, Dictionary<int, string> overrides = null)
        {
            try
            {
                var badArrow = t.Arrow.FirstOrDefault(x => !ValidArrows.Contains(x));
                if (badArrow != null) throw new Exception($"'{badArrow}' is not an arrow the client can draw.");
                if (t.RequiredSpell.Any(x => x > 0) && t.MinReqSpe == 0)
                    throw new Exception("Set MinimumSpecificRequired to at least 1, or the prerequisites are ignored.");

                // aa_talents: the spell-rank data
                _talentsAdapter.Execute(
                    $"UPDATE `aa_talents` SET " +
                    $"SpellRank1 = {t.SpellRank1}, SpellRank2 = {t.SpellRank2}, SpellRank3 = {t.SpellRank3}, " +
                    $"SpellRank4 = {t.SpellRank4}, SpellRank5 = {t.SpellRank5}, " +
                    $"Talent_Type = '{_talentsAdapter.EscapeString(t.TalentType)}', " +
                    $"Comment = '{_talentsAdapter.EscapeString(t.TalentComment)}' " +
                    $"WHERE ID = {t.IDTalent};");

                // aa_talent_slot: position, prerequisites, arrows, requirements
                var setClauses = new List<string>
                {
                    $"Comment = '{_talentsAdapter.EscapeString(t.SlotComment)}'",
                    $"`row` = {t.Row}", $"`column` = {t.Column}",
                    $"MinumumRequiredTalents = {t.MinReqTal}",
                    $"MinimumRequiredLevel = {t.MinReqLvl}",
                    $"MinimumSpecificRequired = {t.MinReqSpe}"
                };
                for (int i = 0; i < 9; i++)
                    setClauses.Add($"Requiredspell{i + 1} = {t.RequiredSpell[i]}");
                for (int i = 0; i < 9; i++)
                    setClauses.Add($"Arrow{i + 1} = '{_talentsAdapter.EscapeString(t.Arrow[i])}'");

                if (!_selectedSpec.IsAffinity)
                    setClauses.Add($"Specialization_Type = '{Esc(t.SpecializationType)}'");
                _talentsAdapter.Execute(
                    $"UPDATE `{SlotTable}` SET {string.Join(", ", setClauses)} WHERE ID = {t.SlotID};");
                if (overrides != null) SaveOverrides(t, overrides);

                LoadTalentsForSpec();
            }
            catch (Exception ex)
            {
                ShowError("Failed to save talent", ex);
            }
        }

        private void AddTalentButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSpec == null || _talentsAdapter == null) return;

            try
            {
                InsertTalent(_talents.Count == 0 ? 0 : _talents.Max(x => x.Row) + 1, _selectedSpec.IsAffinity ? 12 : 0);

                LoadTalentsForSpec();
            }
            catch (Exception ex)
            {
                ShowError("Failed to create talent", ex);
            }
        }

        private void DeleteTalentButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTalent == null || _selectedSpec == null) return;
            var label = string.IsNullOrEmpty(_selectedTalent.SlotComment) ? "SpellRank1 " + _selectedTalent.SpellRank1 : _selectedTalent.SlotComment;
            if (MessageBox.Show(this, $"Delete this talent ({label})?", "Confirm delete",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            try
            {
                DeleteSlot(_selectedTalent);
                LoadTalentsForSpec();
            }
            catch (Exception ex)
            {
                ShowError("Failed to delete talent", ex);
            }
        }

        private void SaveAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedSpec != null) SaveSpec(_selectedSpec);
            if (_selectedTalent != null) SaveTalent(_selectedTalent); // overrides: use Save Talent
        }

        #endregion

        #region Affinities and shared helpers

        private static readonly HashSet<string> ValidArrows = new HashSet<string>(
            "0 N NN NE NNEE NNE NEE E EE SE SSEE SSE SEE S SS SW SSWW SSW SWW W WW NW NNWW NNW NWW".Split(' '));

        private string Esc(string value) => _talentsAdapter.EscapeString(value ?? "");

        private string SlotTable => _selectedSpec.IsAffinity ? "aa_affinity_talent_slot" : "aa_talent_slot";

        private string AffinityTreeQuery() =>
            "SELECT s.ID AS SlotID, s.IDAffinity AS IDSpec, s.IDTalent, t.Class, 0 AS Specialization, " +
            "t.SpellRank1, t.SpellRank2, t.SpellRank3, t.SpellRank4, t.SpellRank5, t.Talent_Type, " +
            "'affinity' AS Specialization_Type, s.`row`, s.`column`, " +
            string.Join(", ", Enumerable.Range(1, 9).Select(i => $"s.Requiredspell{i}, s.Arrow{i}")) + ", " +
            "s.MinumumRequiredTalents, s.MinimumRequiredLevel, s.MinimumSpecificRequired, " +
            "s.Comment AS Slot_Comment, t.Comment AS Talent_Comment " +
            "FROM `aa_affinity_talent_slot` s JOIN `aa_talents` t ON t.ID = s.IDTalent " +
            $"WHERE s.IDAffinity = {_selectedSpec.Id};";

        private int InsertTalentDefinition(string type, int[] spells, string comment)
        {
            var ranks = string.Join(", ", Enumerable.Range(0, 5).Select(i => i < spells.Length ? spells[i] : 0));
            _talentsAdapter.Execute(
                "INSERT INTO `aa_talents` (SpellRank1, SpellRank2, SpellRank3, SpellRank4, SpellRank5, Talent_Type, Comment, Class) " +
                $"VALUES ({ranks}, '{Esc(type)}', '{Esc(comment)}', '{Esc(SelectedClass)}');");
            return Convert.ToInt32(_talentsAdapter.QuerySingleValue("SELECT LAST_INSERT_ID();"));
        }

        private void InsertTalent(int row, int column)
        {
            var parent = _selectedSpec.IsAffinity ? _selectedSpec.Id : FindOrCreateSpecializationId();
            var idTalent = InsertTalentDefinition("passive", new int[0], "New Talent");
            var arrows = string.Join(", ", Enumerable.Range(1, 9).Select(i => $"Arrow{i}"));
            var zeros = string.Join(", ", Enumerable.Repeat("'0'", 9));
            var type = column >= 23 ? "BS" : column >= 16 ? "spec" : "class";
            _talentsAdapter.Execute(
                $"INSERT INTO `{SlotTable}` ({(_selectedSpec.IsAffinity ? "IDAffinity" : "IDSpec, Specialization_Type")}, " +
                $"IDTalent, Comment, `row`, `column`, {arrows}) VALUES (" +
                $"{parent}, {(_selectedSpec.IsAffinity ? "" : $"'{type}', ")}{idTalent}, 'New Talent', {row}, {column}, {zeros});");
        }

        /// <summary>Removes a slot. Talent definitions can be shared (copied class trees,
        /// affinities), so they are only deleted once nothing references them.</summary>
        private void DeleteSlot(TalentSlotRow t)
        {
            var overrideIds = new List<int>();
            if (_selectedSpec.IsAffinity)
                foreach (DataRow row in _talentsAdapter.Query($"SELECT IDTalent FROM `aa_affinity_slot_override` WHERE IDSlot = {t.SlotID};").Rows)
                    overrideIds.Add(Convert.ToInt32(row["IDTalent"]));
            _talentsAdapter.Execute($"DELETE FROM `{SlotTable}` WHERE ID = {t.SlotID};"); // overrides cascade
            foreach (var id in overrideIds.Concat(new[] { t.IDTalent }))
                DeleteTalentIfUnused(id);
        }

        private void DeleteTalentIfUnused(int id)
        {
            var unused = string.Join(" AND ", new[] { "aa_talent_slot", "aa_affinity_talent_slot", "aa_affinity_slot_override" }
                .Select(table => $"NOT EXISTS (SELECT 1 FROM `{table}` WHERE IDTalent = {id})"));
            _talentsAdapter.Execute($"DELETE FROM `aa_talents` WHERE ID = {id} AND {unused};");
        }

        /// <summary>One field per specialization: the spell ids this slot gives that spec instead.</summary>
        private Dictionary<int, string> AddOverrideFields(TalentSlotRow t)
        {
            var values = new Dictionary<int, string>();
            foreach (var spec in _specs.Where(x => !x.IsAffinity))
            {
                var id = spec.Id;
                var table = _talentsAdapter.Query(
                    "SELECT t.SpellRank1, t.SpellRank2, t.SpellRank3, t.SpellRank4, t.SpellRank5 FROM `aa_affinity_slot_override` o " +
                    $"JOIN `aa_talents` t ON t.ID = o.IDTalent WHERE o.IDSlot = {t.SlotID} AND o.Specialization = {id};");
                values[id] = table.Rows.Count == 0 ? "" : string.Join(",",
                    table.Rows[0].ItemArray.Select(Convert.ToInt32).Where(x => x > 0));
                AddField(TalentEditorPanel, $"{spec.Name} override spells (e.g. 95001,95002; empty = default)",
                    () => values[id], v => values[id] = v);
            }
            return values;
        }

        private void SaveOverrides(TalentSlotRow t, Dictionary<int, string> overrides)
        {
            foreach (var entry in overrides)
            {
                var spells = entry.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => ParseInt(x, 0)).Where(x => x > 0).Take(5).ToArray();
                var where = $"WHERE IDSlot = {t.SlotID} AND Specialization = {entry.Key}";
                var existing = _talentsAdapter.QuerySingleValue($"SELECT IDTalent FROM `aa_affinity_slot_override` {where};");
                var oldId = existing == null || existing == DBNull.Value ? 0 : Convert.ToInt32(existing);
                _talentsAdapter.Execute($"DELETE FROM `aa_affinity_slot_override` {where};");
                if (spells.Length > 0)
                {
                    var newId = InsertTalentDefinition(t.TalentType, spells, t.TalentComment + " (override)");
                    _talentsAdapter.Execute(
                        "INSERT INTO `aa_affinity_slot_override` (IDSlot, Specialization, IDTalent) " +
                        $"VALUES ({t.SlotID}, {entry.Key}, {newId});");
                }
                if (oldId > 0) DeleteTalentIfUnused(oldId);
            }
        }

        private void RenderAffinityEditor(SpecRow a)
        {
            AddField(SpecEditorPanel, "Name", () => a.Name, v => a.Name = v);
            AddField(SpecEditorPanel, "AffinitySpell (unique marker)", () => a.AffinitySpell.ToString(), v => a.AffinitySpell = ParseInt(v, a.AffinitySpell));
            AddField(SpecEditorPanel, "Icon", () => a.Icon, v => a.Icon = v);
            AddField(SpecEditorPanel, "Background", () => a.Background, v => a.Background = v);
            AddField(SpecEditorPanel, "Description", () => a.Description, v => a.Description = v, multiline: true);
            AddField(SpecEditorPanel, "MinimumLevel", () => a.MinimumLevel.ToString(), v => a.MinimumLevel = ParseInt(v, a.MinimumLevel));
            AddField(SpecEditorPanel, "SortOrder", () => a.SortOrder.ToString(), v => a.SortOrder = ParseInt(v, a.SortOrder));
            for (var i = 0; i < 3; i++)
            {
                var idx = i;
                AddField(SpecEditorPanel, $"Sample spell {idx + 1} (0 = none)",
                    () => a.SampleSpells[idx].ToString(), v => a.SampleSpells[idx] = ParseInt(v, a.SampleSpells[idx]));
            }
            var cropLabels = new[] { "BackgroundContentRight", "BackgroundContentBottom", "BackgroundVisibleWidth" };
            for (var i = 0; i < 3; i++)
            {
                var idx = i;
                // always use a decimal point, whatever the Windows regional settings are
                AddField(SpecEditorPanel, cropLabels[idx] + " (0 to 1)",
                    () => a.Crop[idx].ToString(CultureInfo.InvariantCulture),
                    v =>
                    {
                        double d;
                        if (double.TryParse(v.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                            && d >= 0 && d <= 1)
                            a.Crop[idx] = d;
                    });
            }
            var specNames = string.Join(", ", _specs.Where(x => !x.IsAffinity).Select(x => $"{x.Id} = {x.Name}"));
            AddField(SpecEditorPanel, $"Allowed spec ids, comma separated; empty = all ({specNames})",
                () => a.AllowedSpecs, v => a.AllowedSpecs = v);
            var save = new Button { Content = "Save Affinity", Margin = new Thickness(0, 8, 0, 4) };
            save.Click += (s, e) => SaveAffinity(a);
            SpecEditorPanel.Children.Add(save);
        }

        private void SaveAffinity(SpecRow a)
        {
            try
            {
                _talentsAdapter.Execute(
                    $"UPDATE `aa_affinity` SET Name = '{Esc(a.Name)}', AffinitySpell = {a.AffinitySpell}, Icon = '{Esc(a.Icon)}', " +
                    $"Background = '{Esc(a.Background)}', Description = '{Esc(a.Description)}', " +
                    $"MinimumLevel = {a.MinimumLevel}, SortOrder = {a.SortOrder}, " +
                    $"Spell1 = {a.SampleSpells[0]}, Spell2 = {a.SampleSpells[1]}, Spell3 = {a.SampleSpells[2]}, " +
                    FormattableString.Invariant($"BackgroundContentRight = {a.Crop[0]}, BackgroundContentBottom = {a.Crop[1]}, ") +
                    FormattableString.Invariant($"BackgroundVisibleWidth = {a.Crop[2]} ") +
                    $"WHERE ID = {a.Id};");

                // validate first: a typo must not silently open the affinity to every spec
                var valid = _specs.Where(x => !x.IsAffinity).Select(x => x.Id).ToList();
                var allowed = a.AllowedSpecs.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => ParseInt(x, 0)).Distinct().ToList();
                if (allowed.Any(x => !valid.Contains(x)))
                    throw new Exception("Allowed specs contains an id that is not a specialization of this class.");
                _talentsAdapter.Execute($"DELETE FROM `aa_affinity_spec` WHERE IDAffinity = {a.Id};");
                foreach (var spec in allowed)
                    _talentsAdapter.Execute($"INSERT INTO `aa_affinity_spec` (IDAffinity, Specialization) VALUES ({a.Id}, {spec});");
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to save affinity", ex);
            }
        }

        private void AddAffinityButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(SelectedClass) || _talentsAdapter == null) return;
            try
            {
                var next = Convert.ToInt32(_talentsAdapter.QuerySingleValue("SELECT IFNULL(MAX(AffinitySpell), 92000) + 1 FROM `aa_affinity`;"));
                _talentsAdapter.Execute(
                    "INSERT INTO `aa_affinity` (Class, Name, AffinitySpell, Icon) VALUES " +
                    $"('{Esc(SelectedClass)}', 'New Affinity {next}', {next}, '');");
                LoadSpecs();
            }
            catch (Exception ex)
            {
                ShowError("Failed to create affinity", ex);
            }
        }

        #endregion

        #region Glyphs and talent points

        private static int Num(object value) => value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);

        /// <summary>A plain grid over one table. Edit cells, add in the last row, Delete key removes a row.</summary>
        private void OpenGrid(string title, DataTable data, Action<DataTable> save)
        {
            var grid = new DataGrid { ItemsSource = data.DefaultView, CanUserAddRows = true, CanUserDeleteRows = true };
            grid.AutoGeneratingColumn += (s, e) => { if (e.PropertyName == "ID") e.Column.IsReadOnly = true; };
            var button = new Button { Content = "Save", Margin = new Thickness(4) };
            DockPanel.SetDock(button, Dock.Bottom);
            var panel = new DockPanel();
            panel.Children.Add(button);
            panel.Children.Add(grid);
            var window = new Window { Title = title, Width = 760, Height = 560, Owner = this, Content = panel };
            button.Click += (s, e) =>
            {
                try
                {
                    grid.CommitEdit(DataGridEditingUnit.Row, true);
                    save(data);
                    window.Close();
                }
                catch (Exception ex)
                {
                    ShowError("Failed to save", ex);
                }
            };
            window.ShowDialog();
        }

        private void GlyphsButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(SelectedClass) || _talentsAdapter == null) return;
            try
            {
                var data = _talentsAdapter.Query(
                    $"SELECT ID, Type, SpellID, MinimumLevel, Comment FROM `aa_glyph` WHERE Class = '{Esc(SelectedClass)}' ORDER BY Type, ID;");
                data.Columns.Add("AllowedSpecs", typeof(string));
                foreach (DataRow row in data.Rows)
                    row["AllowedSpecs"] = string.Join(",", _talentsAdapter
                        .Query($"SELECT Specialization FROM `aa_glyph_spec` WHERE IDGlyph = {Num(row["ID"])};")
                        .Rows.Cast<DataRow>().Select(r => r["Specialization"].ToString()));
                data.AcceptChanges();
                OpenGrid($"{SelectedClass} glyphs (Type: 1 prime, 2 major, 3 minor; AllowedSpecs empty = all)", data, SaveGlyphs);
            }
            catch (Exception ex)
            {
                ShowError("Failed to load glyphs", ex);
            }
        }

        private void SaveGlyphs(DataTable data)
        {
            var specs = _specs.Where(x => !x.IsAffinity).Select(x => x.Id).ToList();
            var changed = data.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Unchanged).ToList();
            Func<DataRow, List<int>> allowed = r => r["AllowedSpecs"].ToString()
                .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => ParseInt(x, 0)).Distinct().ToList();

            // check everything before writing anything
            foreach (var row in changed.Where(r => r.RowState != DataRowState.Deleted))
            {
                if (Num(row["Type"]) < 1 || Num(row["Type"]) > 3) throw new Exception("Type must be 1, 2 or 3.");
                if (Num(row["SpellID"]) <= 0) throw new Exception("Every glyph needs a SpellID.");
                if (allowed(row).Any(x => !specs.Contains(x))) throw new Exception("AllowedSpecs has an unknown specialization id.");
                var spell = Num(row["SpellID"]);
                var used = _talentsAdapter.QuerySingleValue(
                    $"SELECT COUNT(*) FROM `aa_talents` WHERE Class = '{Esc(SelectedClass)}' AND {spell} IN (SpellRank1, SpellRank2, SpellRank3, SpellRank4, SpellRank5);");
                if (Num(used) > 0) throw new Exception($"Spell {spell} is already used by a talent.");
            }
            // deletions first, so their spell ids can be reused
            foreach (var row in changed.OrderBy(r => r.RowState == DataRowState.Deleted ? 0 : 1))
            {
                if (row.RowState == DataRowState.Deleted)
                {
                    _talentsAdapter.Execute($"DELETE FROM `aa_glyph` WHERE ID = {Num(row["ID", DataRowVersion.Original])};");
                    continue;
                }
                var values = $"Type = {Num(row["Type"])}, SpellID = {Num(row["SpellID"])}, " +
                    $"MinimumLevel = {Math.Max(1, Num(row["MinimumLevel"]))}, Comment = '{Esc(row["Comment"].ToString())}'";
                var id = Num(row["ID"]);
                if (row.RowState == DataRowState.Added)
                {
                    _talentsAdapter.Execute($"INSERT INTO `aa_glyph` SET Class = '{Esc(SelectedClass)}', {values};");
                    id = Num(_talentsAdapter.QuerySingleValue("SELECT LAST_INSERT_ID();"));
                }
                else
                    _talentsAdapter.Execute($"UPDATE `aa_glyph` SET {values} WHERE ID = {id};");
                _talentsAdapter.Execute($"DELETE FROM `aa_glyph_spec` WHERE IDGlyph = {id};");
                foreach (var spec in allowed(row))
                    _talentsAdapter.Execute($"INSERT INTO `aa_glyph_spec` (IDGlyph, Specialization) VALUES ({id}, {spec});");
            }
        }

        private static readonly string[] PointColumns =
            { "Level", "ClassPoints", "SpecPoints", "Extra1", "Extra2", "Extra3", "Extra4", "Extra5" };

        private void PointsButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(SelectedClass) || _talentsAdapter == null) return;
            try
            {
                var data = _talentsAdapter.Query(
                    $"SELECT {string.Join(", ", PointColumns)} FROM `aa_talent_points` WHERE Class = '{Esc(SelectedClass)}' ORDER BY Level;");
                data.AcceptChanges();
                OpenGrid($"{SelectedClass} points per level (Extra1-3: prime, major, minor glyph sockets)", data, SavePoints);
            }
            catch (Exception ex)
            {
                ShowError("Failed to load talent points", ex);
            }
        }

        private void SavePoints(DataTable data)
        {
            var changed = data.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Unchanged)
                .OrderBy(r => r.RowState == DataRowState.Deleted ? 0 : 1).ToList();
            foreach (var row in changed)
            {
                var original = row.RowState == DataRowState.Added ? 0 : Num(row["Level", DataRowVersion.Original]);
                var where = $"WHERE Class = '{Esc(SelectedClass)}' AND Level = {original}";
                if (row.RowState == DataRowState.Deleted)
                {
                    _talentsAdapter.Execute($"DELETE FROM `aa_talent_points` {where};");
                    continue;
                }
                var values = string.Join(", ", PointColumns.Select(c => $"`{c}` = {Num(row[c])}"));
                _talentsAdapter.Execute(row.RowState == DataRowState.Added
                    ? $"INSERT INTO `aa_talent_points` SET Class = '{Esc(SelectedClass)}', {values};"
                    : $"UPDATE `aa_talent_points` SET {values} {where};");
            }
        }

        #endregion

        #region Background art + non-spell icon lookups (talents DB paths, loaded like the client loads them)

        /// <summary>Loads a spec's background art and crops it exactly the way
        /// TalentsClient.lua's ApplyCroppedBackground does client-side: keep only the
        /// right-hand BackgroundVisibleWidth slice of the real (BackgroundContentRight x
        /// BackgroundContentBottom) art, ignoring any transparent padding beyond that.
        /// Source path and crop fractions both come from aaa_custom_spell_tab, same as the
        /// client reads them - this isn't a separate/guessed path.</summary>
        private ImageSource GetCroppedBackgroundImage(SpecRow spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.Background)) return null;

            var cacheKey = $"{spec.Background}|{spec.BackgroundContentRight}|{spec.BackgroundContentBottom}|{spec.BackgroundVisibleWidth}";
            if (_backgroundCache.TryGetValue(cacheKey, out var cached)) return cached;

            ImageSource result = null;
            try
            {
                var fullImage = BlpManager.GetInstance().GetImageSourceFromBlpPath(spec.Background + ".blp") as BitmapSource;
                if (fullImage != null && fullImage.PixelWidth > 0 && fullImage.PixelHeight > 0)
                {
                    var right = spec.BackgroundContentRight;
                    var left = Math.Max(0, spec.BackgroundContentRight - spec.BackgroundVisibleWidth);
                    var bottom = spec.BackgroundContentBottom;

                    var pxLeft = (int)(left * fullImage.PixelWidth);
                    var pxWidth = Math.Max(1, (int)((right - left) * fullImage.PixelWidth));
                    var pxHeight = Math.Max(1, (int)(bottom * fullImage.PixelHeight));

                    // Clamp so a slightly-off crop fraction can't produce an out-of-bounds rect
                    pxLeft = Math.Min(pxLeft, fullImage.PixelWidth - 1);
                    pxWidth = Math.Min(pxWidth, fullImage.PixelWidth - pxLeft);
                    pxHeight = Math.Min(pxHeight, fullImage.PixelHeight);

                    if (pxWidth > 0 && pxHeight > 0)
                    {
                        var cropped = new CroppedBitmap(fullImage, new Int32Rect(pxLeft, 0, pxWidth, pxHeight));
                        cropped.Freeze();
                        result = cropped;
                    }
                }
            }
            catch
            {
                // leave result null - the background texture path may not resolve on this machine
            }

            _backgroundCache[cacheKey] = result;
            return result;
        }

        /// <summary>Loads an icon by its raw name (e.g. spec.Icon = "Spell_Holy_MagicalSentry"),
        /// the same way the client does via "Interface/Icons/" + tab.icon - no spell ID/DB lookup
        /// involved, since spec-card icons are stored as icon names, not spell IDs.</summary>
        private static ImageSource GetIconByName(string iconName)
        {
            if (string.IsNullOrWhiteSpace(iconName)) return null;
            try
            {
                return BlpManager.GetInstance().GetImageSourceFromBlpPath("Interface\\Icons\\" + iconName + ".blp");
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Role icon paths hardcoded to match the exact same constants
        /// TalentsClient.lua's card builder uses for Role1/Role2 (1=DPS, 2=Tank, 3=Healer).</summary>
        private static ImageSource GetRoleIcon(int role)
        {
            string path;
            switch (role)
            {
                case 1: path = "Interface/talentual_UI/DPS"; break;
                case 2: path = "Interface/talentual_UI/Tank"; break;
                case 3: path = "Interface/talentual_UI/Healer"; break;
                default: return null;
            }
            try
            {
                return BlpManager.GetInstance().GetImageSourceFromBlpPath(path + ".blp");
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region Spell name/icon lookups (main spell DB, via _adapter)

        private string GetSpellName(int spellId)
        {
            if (spellId <= 0) return null;
            if (_spellNameCache.TryGetValue(spellId, out var cached)) return cached;

            string name = $"Unknown ({spellId})";
            try
            {
                if (_adapter != null)
                {
                    var value = _adapter.QuerySingleValue($"SELECT SpellName0 FROM `spell` WHERE ID = {spellId};");
                    if (value != null && value != DBNull.Value && !string.IsNullOrEmpty(value.ToString()))
                        name = value.ToString();
                }
            }
            catch
            {
                // leave the "Unknown (id)" fallback - the main spell DB might not be configured/reachable
            }

            _spellNameCache[spellId] = name;
            return name;
        }

        private ImageSource GetSpellIcon(int spellId)
        {
            if (spellId <= 0) return null;
            if (_spellIconCache.TryGetValue(spellId, out var cached)) return cached;

            ImageSource image = null;
            try
            {
                if (_adapter != null)
                {
                    var iconIdObj = _adapter.QuerySingleValue($"SELECT SpellIconID FROM `spell` WHERE ID = {spellId};");
                    if (iconIdObj != null && iconIdObj != DBNull.Value)
                    {
                        var iconId = Convert.ToUInt32(iconIdObj);
                        var loadIcons = DBCManager.GetInstance().FindDbcForBinding("SpellIcon") as SpellIconDBC;
                        if (loadIcons != null)
                        {
                            var filePath = loadIcons.GetIconPath(iconId) + ".blp";
                            image = BlpManager.GetInstance().GetImageSourceFromBlpPath(filePath);
                        }
                    }
                }
            }
            catch
            {
                // leave image null - icon lookup depends on the main spell DB + DBC folder being configured
            }

            _spellIconCache[spellId] = image;
            return image;
        }

        #endregion

        #region Small form-building helpers

        private void ShowError(string context, Exception ex)
        {
            MessageBox.Show(this, context + ":\n" + ex.Message, "Talent Tree Editor",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static void AddField(Panel parent, string label, Func<string> getter, Action<string> setter, bool multiline = false)
        {
            parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 6, 0, 2), FontSize = 11, Foreground = Brushes.Silver });
            var box = new TextBox
            {
                Text = getter() ?? "",
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Height = multiline ? 60 : double.NaN
            };
            box.LostFocus += (s, e) => setter(box.Text);
            parent.Children.Add(box);
        }

        private static int ParseInt(string value, int fallback) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : fallback;

        private static float ParseFloat(string value, float fallback) =>
            float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : fallback;

        #endregion
    }

    /// <summary>Row from aaa_custom_spell_tab - the spec CARD metadata table (name/icon/background/
    /// description/etc shown on the specialization-picker cards), separate from aa_specialization.</summary>
    public class SpecRow
    {
        public string Class;
        public int Id;
        public string Name { get; set; }
        public bool IsAffinity;
        public string AllowedSpecs = "";
        public int[] SampleSpells = new int[3];
        // right edge, bottom edge, visible width of the card background (0-1)
        public double[] Crop = { 0.79, 0.76, 0.25 };
        public int AffinitySpell, MinimumLevel, SortOrder;
        public int TP;
        public int MaxActiveSpells;
        public string Icon;
        public string Background;
        public int SpecSpell;
        public string Description;
        public int Spell1, Spell2, Spell3, Spell4, Spell5, Spell6;
        public int Role1, Role2;
        public string Stat;
        public float BackgroundContentRight = 0.79f;
        public float BackgroundContentBottom = 0.76f;
        public float BackgroundVisibleWidth = 0.25f;

        public static SpecRow FromDataRow(DataRow row) => new SpecRow
        {
            Class = row["Class"].ToString(),
            Id = Convert.ToInt32(row["Id"]),
            Name = row["Name"].ToString(),
            TP = Convert.ToInt32(row["TP"]),
            MaxActiveSpells = Convert.ToInt32(row["MaxActiveSpells"]),
            Icon = row["Icon"].ToString(),
            Background = row["Background"].ToString(),
            SpecSpell = Convert.ToInt32(row["SpecSpell"]),
            Description = row["Description"].ToString(),
            Spell1 = Convert.ToInt32(row["Spell1"]),
            Spell2 = Convert.ToInt32(row["Spell2"]),
            Spell3 = Convert.ToInt32(row["Spell3"]),
            Spell4 = Convert.ToInt32(row["Spell4"]),
            Spell5 = Convert.ToInt32(row["Spell5"]),
            Spell6 = Convert.ToInt32(row["Spell6"]),
            Role1 = Convert.ToInt32(row["Role1"]),
            Role2 = Convert.ToInt32(row["Role2"]),
            Stat = row["Stat"].ToString(),
            BackgroundContentRight = Convert.ToSingle(row["BackgroundContentRight"]),
            BackgroundContentBottom = Convert.ToSingle(row["BackgroundContentBottom"]),
            BackgroundVisibleWidth = Convert.ToSingle(row["BackgroundVisibleWidth"]),
        };
    }

    /// <summary>Row read from the aa_vista_talent_slots view (aa_talent_slot join aa_specialization
    /// join aa_talents). SlotID/IDTalent are kept so Save/Delete can write to aa_talent_slot /
    /// aa_talents directly, since the view itself isn't writable.</summary>
    public class TalentSlotRow
    {
        public int SlotID;   // aa_talent_slot.ID
        public int IDSpec;   // aa_talent_slot.IDSpec -> aa_specialization.ID
        public int IDTalent; // aa_talent_slot.IDTalent -> aa_talents.ID

        public string Class;
        public int Specialization; // aa_specialization.Specialization (per-class spec number)

        public int SpellRank1, SpellRank2, SpellRank3, SpellRank4, SpellRank5;
        public string TalentType;         // aa_talents.Talent_Type
        public string SpecializationType; // aa_talent_slot.Specialization_Type
        public int Row;
        public int Column;
        public int[] RequiredSpell = new int[9];
        public string[] Arrow = new string[9];
        public int MinReqTal, MinReqLvl, MinReqSpe;
        public string SlotComment;   // aa_talent_slot.Comment
        public string TalentComment; // aa_talents.Comment

        public IEnumerable<int> SpellIds() => new[] { SpellRank1, SpellRank2, SpellRank3, SpellRank4, SpellRank5 }.Where(x => x > 0);
        public IEnumerable<int> RequiredSpellIds() => RequiredSpell.Where(x => x > 0);

        public static TalentSlotRow FromDataRow(DataRow row)
        {
            var t = new TalentSlotRow
            {
                SlotID = Convert.ToInt32(row["SlotID"]),
                IDSpec = Convert.ToInt32(row["IDSpec"]),
                IDTalent = Convert.ToInt32(row["IDTalent"]),
                Class = row["Class"].ToString(),
                Specialization = Convert.ToInt32(row["Specialization"]),
                SpellRank1 = Convert.ToInt32(row["SpellRank1"]),
                SpellRank2 = Convert.ToInt32(row["SpellRank2"]),
                SpellRank3 = Convert.ToInt32(row["SpellRank3"]),
                SpellRank4 = Convert.ToInt32(row["SpellRank4"]),
                SpellRank5 = Convert.ToInt32(row["SpellRank5"]),
                TalentType = row["Talent_Type"].ToString(),
                SpecializationType = row["Specialization_Type"].ToString(),
                Row = Convert.ToInt32(row["row"]),
                Column = Convert.ToInt32(row["column"]),
                MinReqTal = Convert.ToInt32(row["MinumumRequiredTalents"]),
                MinReqLvl = Convert.ToInt32(row["MinimumRequiredLevel"]),
                MinReqSpe = Convert.ToInt32(row["MinimumSpecificRequired"]),
                SlotComment = row["Slot_Comment"] == DBNull.Value ? "" : row["Slot_Comment"].ToString(),
                TalentComment = row["Talent_Comment"] == DBNull.Value ? "" : row["Talent_Comment"].ToString(),
            };
            for (int i = 0; i < 9; i++)
                t.RequiredSpell[i] = Convert.ToInt32(row[$"Requiredspell{i + 1}"]);
            for (int i = 0; i < 9; i++)
                t.Arrow[i] = row[$"Arrow{i + 1}"].ToString();
            return t;
        }
    }
}
