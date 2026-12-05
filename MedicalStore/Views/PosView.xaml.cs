using MedicalStore.Common.Helpers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MedicalStore.BLL.Services;
using MedicalStore.DAL.Entities;
using MedicalStore.Common.Constants;

namespace MedicalStore.Views
{
    public class CartItem : INotifyPropertyChanged
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = "";
        public decimal UnitPrice { get; set; }  // always per-unit
        public int UnitsPerPack { get; set; } = 1;
        public int AvailableStock { get; set; }   // in units

        private int _quantity = 1;

        /// <summary>
        /// Units on the bill. Every way of changing it - packs, loose units, the +/- buttons -
        /// comes through here, so it is never below 1 and never above what is in stock. (Typing
        /// packs used to skip the stock check and the bill then failed at Save.)
        /// </summary>
        public int Quantity
        {
            get => _quantity;
            set
            {
                if (AvailableStock > 0 && value > AvailableStock) value = AvailableStock;
                if (value < 1) value = 1;
                _quantity = value;
                NotifyAll();
            }
        }

        public int Packs
        {
            get => UnitsPerPack > 1 ? _quantity / UnitsPerPack : 0;
            set
            {
                if (UnitsPerPack > 1) Quantity = Math.Max(0, value) * UnitsPerPack + _quantity % UnitsPerPack;
                else NotifyAll();
            }
        }

        public int LooseUnits
        {
            get => UnitsPerPack > 1 ? _quantity % UnitsPerPack : _quantity;
            set
            {
                if (UnitsPerPack > 1) Quantity = (_quantity / UnitsPerPack) * UnitsPerPack + Math.Max(0, value);
                else Quantity = value;
            }
        }

        public int TotalUnits => _quantity;
        public decimal Total => (_quantity * UnitPrice).RoundCurrency();

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        private void NotifyAll()
        {
            OnPropertyChanged(nameof(Quantity));
            OnPropertyChanged(nameof(Packs));
            OnPropertyChanged(nameof(LooseUnits));
            OnPropertyChanged(nameof(TotalUnits));
            OnPropertyChanged(nameof(Total));
        }
    }

    /// <summary>One bill in progress at the counter. Several can be open at once.</summary>
    public class OpenBill
    {
        public ObservableCollection<CartItem> Items { get; } = new();
        public int? CustomerId { get; set; }
        public string CustomerName { get; set; } = "";
        public string Discount { get; set; } = "";
        public DateTime Started { get; set; } = DateTime.Now;
        public bool IsEmpty => Items.Count == 0;
        public decimal Total => Items.Sum(i => i.Total);
    }

    public partial class PosView : Page
    {
        private readonly ProductService _productService = new();
        private readonly CustomerService _customerService = new();
        private readonly SaleService _saleService = new();
        private readonly ReturnService _returnService = new();

        private readonly List<OpenBill> _bills = new();
        private int _index;
        private OpenBill Current => _bills[_index];
        private ObservableCollection<CartItem> _cart => Current.Items;

        // Set while a bill is being put on screen, so loading its customer and discount does
        // not count as the cashier changing them.
        private bool _showing;

        public PosView()
        {
            InitializeComponent();
            LoadCustomers();
            LoadOpenBills();
            ShowBill(_index);
            LoadTodaySales();
            if (lblBillingDateTime != null)
                lblBillingDateTime.Text = DateTime.Now.ToString("dd/MM/yyyy  hh:mm tt");
        }

        private void Page_Loaded(object sender, RoutedEventArgs e) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => txtProductSearch.Focus()));

        public void RefreshData()
        {
            LoadCustomers();
            ShowBill(_index);
            LoadTodaySales();
        }

        private void LoadTodaySales()
        {
            try
            {
                var today = DateTime.Now.Date;
                var end = today.AddDays(1).AddTicks(-1);
                var sales = _saleService.GetByDateRange(today, end);

                lblTodayTotal.Text = $"{(sales.Sum(s => s.NetAmount)).FormatRs()}";
                // Returns made today change today's profit (their profit change is booked on
                // the day of the return), so they are counted here too.
                lblTodayProfit.Text = $"{(sales.Sum(s => s.Profit) + _saleService.GetReturnsProfitImpact(today, end)).FormatRs()}";
                lblTodayDue.Text = $"{(sales.Sum(s => Math.Max(0, s.DueAmount))).FormatRs()}";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading today sales: {ex.Message}");
            }
        }

        private List<Customer> _customers = new();

        private void LoadCustomers()
        {
            try
            {
                _showing = true;
                _customers = _customerService.GetAll();
                cmbCustomer.ItemsSource = _customers;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading customers in POS: {ex.Message}", "POS Error");
            }
            finally { _showing = false; }
        }

        private int? WalkInId => _customers.FirstOrDefault(c => c.IsWalkIn)?.Id ?? _customers.FirstOrDefault()?.Id;

        // ============================================================ open bills

        private static string BillsFile =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "open-bills.json");

        private sealed record SavedLine(int ProductId, int Quantity);
        private sealed record SavedBill(int? CustomerId, string Discount, DateTime Started, List<SavedLine> Lines);

        /// <summary>
        /// Bills left open when the program was last closed come back, so a customer who went
        /// to fetch money still has their bill. Prices and stock are read fresh.
        /// </summary>
        private void LoadOpenBills()
        {
            try
            {
                if (File.Exists(BillsFile))
                {
                    var saved = JsonSerializer.Deserialize<List<SavedBill>>(File.ReadAllText(BillsFile)) ?? new();
                    foreach (var sb in saved.Where(b => b.Lines.Count > 0))
                    {
                        var bill = NewOpenBill();
                        bill.CustomerId = sb.CustomerId;
                        bill.CustomerName = _customers.FirstOrDefault(c => c.Id == sb.CustomerId)?.Name ?? "";
                        bill.Discount = sb.Discount;
                        bill.Started = sb.Started;
                        foreach (var line in sb.Lines)
                        {
                            var p = _productService.GetById(line.ProductId);
                            if (p == null || !p.IsActive) continue;
                            var item = MakeItem(p, PriceOf(p));
                            item.Quantity = line.Quantity;
                            Hook(bill, item);
                            bill.Items.Add(item);
                        }
                        if (!bill.IsEmpty) _bills.Add(bill);
                    }
                }
            }
            catch { /* an unreadable file only loses the parked bills, never the program */ }

            _bills.Add(NewOpenBill());          // a fresh bill, with any parked ones behind it
            _index = _bills.Count - 1;
        }

        private void SaveOpenBills()
        {
            try
            {
                var data = _bills.Where(b => !b.IsEmpty).Select(b => new SavedBill(b.CustomerId, b.Discount, b.Started,
                    b.Items.Select(i => new SavedLine(i.ProductId, i.Quantity)).ToList())).ToList();
                if (data.Count == 0) { if (File.Exists(BillsFile)) File.Delete(BillsFile); }
                else File.WriteAllText(BillsFile, JsonSerializer.Serialize(data));
            }
            catch { /* saving the parked bills must never stop a sale */ }
        }

        private OpenBill NewOpenBill()
        {
            var bill = new OpenBill();
            bill.Items.CollectionChanged += (_, _) =>
            {
                if (ReferenceEquals(bill, CurrentOrNull)) UpdateCalculations();
                SaveOpenBills();
                ShowNavigator();
            };
            return bill;
        }

        private OpenBill? CurrentOrNull => _index >= 0 && _index < _bills.Count ? _bills[_index] : null;

        private void Hook(OpenBill bill, CartItem item) =>
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(CartItem.Total)) return;
                if (ReferenceEquals(bill, CurrentOrNull)) UpdateCalculations();
                SaveOpenBills();
                ShowNavigator();
            };

        /// <summary>Puts bill number <paramref name="index"/> on screen.</summary>
        private void ShowBill(int index)
        {
            if (_bills.Count == 0) _bills.Add(NewOpenBill());
            _index = Math.Clamp(index, 0, _bills.Count - 1);
            var bill = Current;

            _showing = true;
            try
            {
                dgCart.ItemsSource = bill.Items;
                var cid = bill.CustomerId ?? WalkInId;
                cmbCustomer.SelectedValue = cid;
                if (cmbCustomer.SelectedItem == null && cmbCustomer.Items.Count > 0) cmbCustomer.SelectedIndex = 0;
                txtDiscount.Text = bill.Discount;
                txtPaidAmount.Text = "";
            }
            finally { _showing = false; }

            ShowCustomerBalance();
            UpdateCalculations();
            ShowNavigator();
        }

        private void ShowNavigator()
        {
            if (lblBillNo == null) return;
            lblBillNo.Text = $"Bill {_index + 1} of {_bills.Count}";
            btnPrevBill.IsEnabled = _index > 0;
            btnNextBill.IsEnabled = _index < _bills.Count - 1;

            var waiting = _bills.Where((b, i) => i != _index && !b.IsEmpty).ToList();
            lblHeld.Visibility = waiting.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            lblHeld.Text = waiting.Count == 0 ? "" :
                "⏸  Waiting: " + string.Join("   ·   ", waiting.Take(4).Select(b =>
                    $"{(string.IsNullOrEmpty(b.CustomerName) ? "Walk-in" : b.CustomerName)} {NetOf(b).FormatRs()} ({b.Started:hh:mm tt})")) +
                (waiting.Count > 4 ? $"   · +{waiting.Count - 4} more" : "") + "     — PgUp / PgDn to open";
        }

        private static decimal NetOf(OpenBill b) => FiguresOf(b.Items, b.Discount).Net;

        private void PrevBill_Click(object sender, RoutedEventArgs e) => GoTo(_index - 1);
        private void NextBill_Click(object sender, RoutedEventArgs e) => GoTo(_index + 1);
        private void NewBill_Click(object sender, RoutedEventArgs e) => NewBill();

        private void Held_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var next = _bills.FindIndex(b => b != Current && !b.IsEmpty);
            if (next >= 0) GoTo(next);
        }

        private void GoTo(int index)
        {
            if (index < 0 || index >= _bills.Count || index == _index) return;
            DropEmptyBillsExcept(index);
            ShowBill(_bills.IndexOf(_target!));
            Say($"Bill {_index + 1} of {_bills.Count}" + (Current.IsEmpty ? " — new bill." : $" — {(string.IsNullOrEmpty(Current.CustomerName) ? "Walk-in" : Current.CustomerName)}, {NetOf(Current).FormatRs()}."));
            FocusSearch();
        }

        private OpenBill? _target;

        /// <summary>Leaving an empty bill throws it away, so the list never fills with blanks.</summary>
        private void DropEmptyBillsExcept(int keepIndex)
        {
            _target = _bills[keepIndex];
            _bills.RemoveAll(b => b != _target && b.IsEmpty);
        }

        /// <summary>
        /// Keeps this bill open and starts a new one for the next customer (F9). The bill on
        /// screen stays in the list, with everything on it, until it is paid or cleared.
        /// </summary>
        private void NewBill()
        {
            if (Current.IsEmpty) { Say("This bill is already empty — add medicines to it."); FocusSearch(); return; }
            var fresh = _bills.FirstOrDefault(b => b.IsEmpty);
            if (fresh == null) { fresh = NewOpenBill(); _bills.Add(fresh); }
            ShowBill(_bills.IndexOf(fresh));
            Say($"New bill. The previous one is kept — PgUp to go back to it.");
            FocusSearch();
        }

        // ================================================================ search

        private void txtProductSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (txtProductSearch == null || lstSearchResults == null || popupSearch == null)
                return;

            var query = txtProductSearch.Text?.Trim();

            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            {
                popupSearch.IsOpen = false;
                lstSearchResults.ItemsSource = null;
                return;
            }

            var results = Rank(_productService?.Search(query) ?? new(), query);

            if (results.Any())
            {
                lstSearchResults.ItemsSource = results;
                lstSearchResults.SelectedIndex = 0;      // what Enter takes is always highlighted
                lstSearchResults.ScrollIntoView(lstSearchResults.SelectedItem);
                popupSearch.IsOpen = true;
            }
            else
            {
                lstSearchResults.ItemsSource = null;
                popupSearch.IsOpen = false;
            }
        }

        /// <summary>Exact barcode first, then names starting with what was typed, then the rest.</summary>
        private static List<Product> Rank(List<Product> found, string q) =>
            found.OrderBy(p => string.Equals(p.Barcode, q, StringComparison.OrdinalIgnoreCase) ? 0
                             : p.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                 .ThenBy(p => p.Name).ToList();

        /// <summary>
        /// The search box keeps the keyboard: Up / Down move the highlight in the list, Enter
        /// puts the highlighted medicine on the bill, Esc closes the list. Enter on an empty box
        /// goes to the amount received, and Enter there saves the bill.
        /// </summary>
        private void txtProductSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            int count = lstSearchResults.Items.Count;
            switch (e.Key)
            {
                case Key.Down when popupSearch.IsOpen && count > 0:
                    MoveHighlight(+1); e.Handled = true; break;
                case Key.Up when popupSearch.IsOpen && count > 0:
                    MoveHighlight(-1); e.Handled = true; break;
                case Key.PageDown when popupSearch.IsOpen && count > 0:
                    MoveHighlight(+8); e.Handled = true; break;
                case Key.PageUp when popupSearch.IsOpen && count > 0:
                    MoveHighlight(-8); e.Handled = true; break;
                case Key.Escape:
                    if (popupSearch.IsOpen) popupSearch.IsOpen = false; else txtProductSearch.Clear();
                    e.Handled = true; break;
                case Key.Down when !popupSearch.IsOpen && _cart.Count > 0:
                    FocusQty(_cart[^1]); e.Handled = true; break;
                case Key.Enter:
                    e.Handled = true;
                    EnterInSearch();
                    break;
            }
        }

        private void MoveHighlight(int by)
        {
            int count = lstSearchResults.Items.Count;
            int i = Math.Clamp((lstSearchResults.SelectedIndex < 0 ? 0 : lstSearchResults.SelectedIndex) + by, 0, count - 1);
            lstSearchResults.SelectedIndex = i;
            lstSearchResults.ScrollIntoView(lstSearchResults.SelectedItem);
        }

        private void EnterInSearch()
        {
            var text = txtProductSearch.Text.Trim();
            if (popupSearch.IsOpen && lstSearchResults.SelectedItem is Product picked)
            {
                // A scanner types the barcode and Enter faster than the list can matter: an
                // exact barcode goes on at one and the box stays ready for the next scan.
                bool scanned = string.Equals(picked.Barcode, text, StringComparison.OrdinalIgnoreCase);
                SelectProductFromList(picked, askQty: !scanned);
                return;
            }
            if (text.Length == 0)
            {
                if (_cart.Count > 0) { txtPaidAmount.Focus(); txtPaidAmount.SelectAll(); }
                return;
            }
            // Typed fast and Enter before the list came up (a scanner, or one short word).
            var found = Rank(_productService.Search(text), text);
            var exact = found.FirstOrDefault(p => string.Equals(p.Barcode, text, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { SelectProductFromList(exact, askQty: false); return; }
            if (found.Count == 1) { SelectProductFromList(found[0], askQty: true); return; }
            if (found.Count == 0) { Say($"Nothing found for \"{text}\"."); SystemSounds(); return; }
            lstSearchResults.ItemsSource = found;
            lstSearchResults.SelectedIndex = 0;
            popupSearch.IsOpen = true;
        }

        private static void SystemSounds() => System.Media.SystemSounds.Beep.Play();

        private void ProductList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && lstSearchResults.SelectedItem is Product product)
            {
                SelectProductFromList(product, askQty: true);
                e.Handled = true;
            }
        }

        /// <summary>
        /// One click on a medicine in the list puts THAT medicine on the bill. The row under the
        /// mouse is taken, not whatever was highlighted before - a click on the scroll bar adds
        /// nothing.
        /// </summary>
        private void ProductList_MouseUp(object sender, MouseButtonEventArgs e)
        {
            var row = ItemsControl.ContainerFromElement(lstSearchResults, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (row?.DataContext is Product product)
            {
                e.Handled = true;
                SelectProductFromList(product, askQty: true);
            }
        }

        private void SelectProductFromList(Product product, bool askQty)
        {
            popupSearch.IsOpen = false;
            lstSearchResults.ItemsSource = null;
            txtProductSearch.Text = "";
            var item = AddToCart(product);
            if (item != null && askQty) FocusQty(item);
            else FocusSearch();
        }

        private void FocusSearch() =>
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => txtProductSearch.Focus()));

        private void NumberValidation(object sender, TextCompositionEventArgs e)
        {
            e.Handled = !System.Text.RegularExpressions.Regex.IsMatch(e.Text, "^[0-9.%]+$");
        }

        // ================================================================ bill lines

        /// <summary>
        /// The price of one unit at the till. A product saved with only a pack price (no unit
        /// sale price) used to come to Rs 0 on the bill; the unit price worked out from the pack
        /// price is used instead.
        /// </summary>
        private static decimal PriceOf(Product p) => p.TillPrice;

        private static CartItem MakeItem(Product p, decimal price) => new()
        {
            ProductId      = p.Id,
            ProductName    = p.Name,
            UnitPrice      = price,
            UnitsPerPack   = p.UnitsPerPack > 0 ? p.UnitsPerPack : 1,
            AvailableStock = p.StockUnits > 0 ? p.StockUnits : p.Quantity
        };

        private CartItem? AddToCart(Product product)
        {
            var existing = _cart.FirstOrDefault(c => c.ProductId == product.Id);
            int availStock = product.StockUnits > 0 ? product.StockUnits : product.Quantity;

            if (existing != null)
            {
                if (existing.Quantity < existing.AvailableStock)
                {
                    existing.Quantity++;
                    Say($"{product.Name}: {existing.Quantity} on the bill.");
                }
                else
                    MessageBox.Show($"Only {existing.AvailableStock} units available in stock.", "Stock Limit");
                SelectRow(existing);
                return existing;
            }

            if (availStock <= 0)
            {
                MessageBox.Show($"\"{product.Name}\" is out of stock.", "Out of Stock");
                return null;
            }

            if (product.ExpiryDate.HasValue && product.ExpiryDate.Value.Date < DateTime.Today)
            {
                MessageBox.Show($"\"{product.Name}\" expired on {product.ExpiryDate:dd/MM/yyyy} and cannot be sold.",
                    "Expired", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            if (product.ExpiryDate <= DateTime.Now.AddDays(AppConstants.NearExpiryDays))
            {
                var result = MessageBox.Show($"Warning: This product expires soon ({product.ExpiryDate:dd/MM/yyyy}).\n\nDo you still want to sell it?", "Expiry Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (result == MessageBoxResult.No) return null;
            }

            decimal price = PriceOf(product);
            if (price <= 0)
            {
                // No price anywhere on the product: ask once, and keep the answer on the product.
                var asked = AskPrice(product);
                if (asked is not decimal p || p <= 0) return null;
                _saleService.SetSalePrice(product.Id, p);
                price = p;
            }

            var newItem = MakeItem(product, price);
            newItem.Quantity = 1;
            Hook(Current, newItem);
            _cart.Add(newItem);
            SelectRow(newItem);
            Say($"{product.Name} added at {price.FormatRs()} a unit" +
                (newItem.UnitsPerPack > 1 ? $" ({(price * newItem.UnitsPerPack).FormatRs()} a pack of {newItem.UnitsPerPack})." : "."));
            return newItem;
        }

        /// <summary>Asks the sale price of one unit for a medicine that has none.</summary>
        private decimal? AskPrice(Product product)
        {
            var box = new TextBox { FontSize = 16, Margin = new Thickness(0, 8, 0, 12), Padding = new Thickness(6, 4, 6, 4) };
            var ok = new Button { Content = "OK", Width = 90, Height = 32, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", Width = 90, Height = 32, IsCancel = true };
            var win = new Window
            {
                Title = "Sale price needed", Width = 420, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                Owner = Window.GetWindow(this),
                Content = new StackPanel
                {
                    Margin = new Thickness(18),
                    Children =
                    {
                        new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13,
                            Text = $"\"{product.Name}\" has no sale price yet.\nEnter the sale price of ONE unit (tablet / capsule / bottle):" },
                        box,
                        new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                            Children = { ok, cancel } }
                    }
                }
            };
            ok.Click += (_, _) => win.DialogResult = true;
            box.Loaded += (_, _) => box.Focus();
            return win.ShowDialog() == true && decimal.TryParse(box.Text, out var v) && v > 0 ? Math.Round(v, 2) : null;
        }

        private void SelectRow(CartItem item)
        {
            dgCart.SelectedItem = item;
            dgCart.ScrollIntoView(item);
        }

        /// <summary>Puts the cursor in a line's units box, ready to type how many.</summary>
        private void FocusQty(CartItem item, string which = "loose")
        {
            SelectRow(item);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                dgCart.UpdateLayout();
                if (dgCart.ItemContainerGenerator.ContainerFromItem(item) is not DataGridRow row) return;
                var box = FindChildren<TextBox>(row).FirstOrDefault(t => (t.Tag as string) == which)
                          ?? FindChildren<TextBox>(row).FirstOrDefault();
                if (box != null) { box.Focus(); Keyboard.Focus(box); box.SelectAll(); }
            }));
        }

        private static IEnumerable<T> FindChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) yield return t;
                foreach (var inner in FindChildren<T>(child)) yield return inner;
            }
        }

        private void QtyBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox t)
            {
                t.SelectAll();
                if (t.DataContext is CartItem item) dgCart.SelectedItem = item;
            }
        }

        /// <summary>
        /// In a units / packs box: Enter takes the number and goes back to the search for the
        /// next medicine; Up / Down move to the line above / below; Delete on an empty box
        /// removes nothing (use the X).
        /// </summary>
        private void QtyBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox t || t.DataContext is not CartItem item) return;
            int i = _cart.IndexOf(item);
            switch (e.Key)
            {
                case Key.Enter:
                    e.Handled = true;
                    t.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                    t.Text = (t.Tag as string) == "packs" ? item.Packs.ToString() : item.LooseUnits.ToString();
                    FocusSearch();
                    break;
                case Key.Up when i > 0:
                    e.Handled = true; FocusQty(_cart[i - 1], (string)t.Tag); break;
                case Key.Down when i < _cart.Count - 1:
                    e.Handled = true; FocusQty(_cart[i + 1], (string)t.Tag); break;
                case Key.Left when (t.Tag as string) == "loose":
                    e.Handled = true; t.GetBindingExpression(TextBox.TextProperty)?.UpdateSource(); FocusQty(item, "packs"); break;
                case Key.Right when (t.Tag as string) == "packs":
                    e.Handled = true; t.GetBindingExpression(TextBox.TextProperty)?.UpdateSource(); FocusQty(item, "loose"); break;
                case Key.Escape:
                    e.Handled = true; FocusSearch(); break;
            }
        }

        private void RemoveItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is CartItem item)
            {
                _cart.Remove(item);
                FocusSearch();
            }
        }

        private void DecreasePack_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is CartItem item && item.Quantity > item.UnitsPerPack)
                item.Quantity -= item.UnitsPerPack;
        }

        private void IncreasePack_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is CartItem item)
            {
                if (item.Quantity + item.UnitsPerPack <= item.AvailableStock)
                    item.Quantity += item.UnitsPerPack;
                else
                    MessageBox.Show($"Cannot add pack. Only {item.AvailableStock} units available in stock.", "Stock Limit");
            }
        }

        private void DecreaseLoose_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is CartItem item && item.Quantity > 1)
                item.Quantity--;
        }

        private void IncreaseLoose_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is CartItem item)
            {
                if (item.Quantity + 1 <= item.AvailableStock)
                    item.Quantity++;
                else
                    MessageBox.Show($"Cannot add unit. Only {item.AvailableStock} units available in stock.", "Stock Limit");
            }
        }

        private void DgCart_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(UpdateCalculations));
        }

        // ================================================================ customer

        private void CmbCustomer_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cmbCustomer.SelectedItem is not Customer customer) return;
            if (!_showing && _bills.Count > 0)
            {
                Current.CustomerId = customer.Id;
                Current.CustomerName = customer.IsWalkIn ? "" : customer.Name;
                SaveOpenBills();
                ShowNavigator();
                Say(customer.IsWalkIn ? "Walk-in customer."
                    : customer.Balance > 0 ? $"{customer.Name} owes {customer.Balance.FormatRs()} from before."
                    : customer.Balance < 0 ? $"{customer.Name} has {Math.Abs(customer.Balance).FormatRs()} credit."
                    : $"{customer.Name} — nothing owed.");
            }
            ShowCustomerBalance();
            UpdateCalculations();
        }

        private void ShowCustomerBalance()
        {
            if (cmbCustomer.SelectedItem is not Customer customer || borderCustBalance == null) return;
            decimal bal = customer.Balance;
            // The old dues / credit show as their own lines under the net amount; the badge
            // said the same thing a third time and pushed the amount box off small screens.
            borderCustBalance.Visibility = Visibility.Collapsed;
            if (bal == 0) return;

            var red = new SolidColorBrush(Color.FromRgb(198, 40, 40));
            var green = new SolidColorBrush(Color.FromRgb(46, 125, 50));
            if (bal > 0)
            {
                borderCustBalance.Background = new SolidColorBrush(Color.FromRgb(255, 235, 238));
                lblBalanceType.Text = "Previous Due Balance:";
                lblBalanceType.Foreground = red;
                lblPreviousBalance.Text = bal.FormatRs();
                lblPreviousBalance.Foreground = red;
                lblPreviousBalance.Tag = "Due";
            }
            else
            {
                borderCustBalance.Background = new SolidColorBrush(Color.FromRgb(232, 245, 233));
                lblBalanceType.Text = "Credit Balance (We owe customer):";
                lblBalanceType.Foreground = green;
                lblPreviousBalance.Text = Math.Abs(bal).FormatRs();
                lblPreviousBalance.Foreground = green;
                lblPreviousBalance.Tag = "Credit";
            }
        }

        // ================================================================ totals

        private void Calculation_Changed(object sender, TextChangedEventArgs e)
        {
            if (!_showing && _bills.Count > 0 && ReferenceEquals(sender, txtDiscount))
            {
                Current.Discount = txtDiscount.Text;
                SaveOpenBills();
            }
            UpdateCalculations();
        }

        /// <summary>Discount in rupees, from "50" or "10%" (or plain "10" when the setting is percent).</summary>
        private static decimal DiscountOf(decimal subTotal, string? text)
        {
            string discText = text?.Trim() ?? "";
            if (string.IsNullOrEmpty(discText)) return 0;
            bool percent = discText.EndsWith("%") || AppConstants.DiscountType == "Percentage";
            if (!decimal.TryParse(discText.Replace("%", ""), out decimal value) || value <= 0) return 0;
            decimal amount = percent ? subTotal * (value / 100) : value;
            return Math.Min(amount, subTotal).RoundCurrency();
        }

        private (decimal SubTotal, decimal Discount, decimal Tax, decimal Net) BillFigures() =>
            FiguresOf(_cart, txtDiscount?.Text);

        /// <summary>What a bill comes to after its discount and tax — the one on screen or a waiting one.</summary>
        private static (decimal SubTotal, decimal Discount, decimal Tax, decimal Net) FiguresOf(IEnumerable<CartItem>? items, string? discountText)
        {
            decimal subTotal = (items?.Sum(c => c?.Total ?? 0) ?? 0).RoundCurrency();
            decimal discount = DiscountOf(subTotal, discountText);
            decimal netAfterDiscount = subTotal - discount;
            decimal tax = AppConstants.TaxRate > 0 ? (netAfterDiscount * (AppConstants.TaxRate / 100)).RoundCurrency() : 0;
            return (subTotal, discount, tax, Math.Max(0, netAfterDiscount + tax));
        }

        private void UpdateCalculations()
        {
            if (_bills.Count == 0 || lblSubTotal == null) return;
            var (subTotal, _, taxAmount, netAmount) = BillFigures();

            if (AppConstants.TaxRate > 0)
            {
                if (gridTax != null) gridTax.Visibility = Visibility.Visible;
                if (lblTaxLabel != null) lblTaxLabel.Text = $"Tax ({AppConstants.TaxRate}%):";
                if (lblTaxAmount != null) lblTaxAmount.Text = taxAmount.FormatRs();
            }
            else if (gridTax != null) gridTax.Visibility = Visibility.Collapsed;

            // Customer existing balance: (+) owes us, adds to the bill; (-) credit, reduces it
            decimal existingBalance = cmbCustomer?.SelectedItem is Customer cust ? cust.Balance : 0;
            decimal finalPayable = netAmount + existingBalance;

            // The amount received fills itself in with what is to be paid - never a negative
            // figure: a customer whose credit covers the bill hands over nothing. (It used to
            // show the credit left as cash "received", and Save then paid it out as change.)
            if (txtPaidAmount != null && !txtPaidAmount.IsKeyboardFocusWithin)
            {
                txtPaidAmount.TextChanged -= Calculation_Changed;
                txtPaidAmount.Text = _cart.Count == 0 && existingBalance <= 0 ? "" : Math.Max(0, finalPayable).ToString("0.##");
                txtPaidAmount.TextChanged += Calculation_Changed;
            }

            if (existingBalance > 0)
            {
                gridPreviousDues.Visibility = Visibility.Visible;
                lblPreviousDuesVal.Text = existingBalance.FormatRs();
                gridAdvance.Visibility = Visibility.Collapsed;
            }
            else if (existingBalance < 0)
            {
                gridPreviousDues.Visibility = Visibility.Collapsed;
                gridAdvance.Visibility = Visibility.Visible;
                decimal creditUsed = Math.Min(netAmount, Math.Abs(existingBalance));
                decimal creditLeft = Math.Abs(existingBalance) - creditUsed;
                lblAdvanceAmount.Text = $"-Rs {creditUsed:N2}" + (creditLeft > 0 ? "" : "  (all used)");
            }
            else
            {
                gridPreviousDues.Visibility = Visibility.Collapsed;
                gridAdvance.Visibility = Visibility.Collapsed;
            }

            borderBal.Visibility = Visibility.Collapsed;
            gridFinalBal.Visibility = Visibility.Visible;
            lblGrandTotal.Text = Math.Max(0, finalPayable).FormatRs();
            gridCreditLeft.Visibility = finalPayable < 0 ? Visibility.Visible : Visibility.Collapsed;
            lblCreditLeft.Text = Math.Abs(Math.Min(0, finalPayable)).FormatRs();

            decimal inputAmount = 0;
            if (!string.IsNullOrWhiteSpace(txtPaidAmount.Text))
                decimal.TryParse(txtPaidAmount.Text, out inputAmount);
            bool isRefund = cmbPaymentAction?.SelectedItem is ComboBoxItem cbi && cbi.Tag?.ToString() == "Refunds";

            decimal change = 0, remainingDue = 0;
            gridChange.Visibility = gridNewDues.Visibility = gridAdvanceAdded.Visibility = Visibility.Collapsed;
            if (!isRefund && finalPayable >= 0)
            {
                if (inputAmount > finalPayable) { change = inputAmount - finalPayable; gridChange.Visibility = Visibility.Visible; }
                else if (inputAmount < finalPayable) { remainingDue = finalPayable - inputAmount; gridNewDues.Visibility = Visibility.Visible; lblDuePrefix.Text = "Remaining Due:"; }
            }

            lblSubTotal.Text = subTotal.FormatRs();
            lblNetAmount.Text = netAmount.FormatRs();
            lblChange.Text = change.FormatRs();
            lblDue.Text = remainingDue.FormatRs();

            btnSavePrint.IsEnabled = _cart.Any();
            btnSaveOnly.IsEnabled = _cart.Any();
        }

        private void ViewCustomerHistory_Click(object sender, RoutedEventArgs e)
        {
            if (cmbCustomer.SelectedItem is Customer customer && !customer.IsWalkIn)
            {
                var dialog = new CustomerLedgerDialog(customer) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
            }
            else
            {
                MessageBox.Show("Please select a registered customer to view history.", "Selection Required");
            }
        }

        private void txtPaidAmount_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && btnSavePrint != null && btnSavePrint.IsEnabled)
            {
                ProcessSale(true);
                e.Handled = true;
            }
        }

        private void SaveAndPrint_Click(object sender, RoutedEventArgs e) => ProcessSale(true);
        private void SaveOnly_Click(object sender, RoutedEventArgs e) => ProcessSale(false);

        /// <summary>For the screen check: lets a test save without a printer.</summary>
        public static bool PrintingDisabled { get; set; }

        private void ProcessSale(bool printInvoice)
        {
            try
            {
                if (_cart.Count == 0)
                {
                    MessageBox.Show("Cart is empty. Add items first.", "Empty Cart");
                    return;
                }
                if (cmbCustomer.SelectedValue == null)
                {
                    MessageBox.Show("Please select a customer.", "Customer Required");
                    return;
                }

                var (subTotal, discountValue, _, billTotal) = BillFigures();

                decimal inputAmount = 0;
                decimal.TryParse(txtPaidAmount.Text, out inputAmount);
                inputAmount = Math.Max(0, inputAmount).RoundCurrency();
                bool isRefund = cmbPaymentAction?.SelectedItem is ComboBoxItem cbi && cbi.Tag?.ToString() == "Refunds";

                // Units, as the cart shows them; the service splits them into packs itself.
                var items = _cart.Select(c => (c.ProductId, 0, c.TotalUnits, c.UnitPrice)).ToList();
                int customerId = (int)cmbCustomer.SelectedValue;

                decimal existingBalance = 0;
                bool isWalkIn = true;
                string customerName = "";
                if (cmbCustomer.SelectedItem is Customer selCust)
                {
                    existingBalance = selCust.Balance;
                    isWalkIn = selCust.IsWalkIn;
                    customerName = selCust.Name;
                }

                decimal finalPayable = billTotal + existingBalance;
                decimal paid = isRefund ? 0 : inputAmount;
                decimal refundOut = 0;

                if (isRefund && inputAmount > 0)
                {
                    // Paying a customer back part of their credit together with the bill.
                    decimal creditAfter = Math.Max(0, -finalPayable);
                    if (isWalkIn || inputAmount > creditAfter)
                    {
                        MessageBox.Show(isWalkIn
                            ? "A walk-in customer has no credit to refund."
                            : $"Only {creditAfter.FormatRs()} of credit is left after this bill, so no more than that can be refunded.",
                            "Refund", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    refundOut = inputAmount;
                }

                decimal changeAmount = 0;
                bool addExcessToCredit = false;
                decimal toPay = Math.Max(0, finalPayable);

                if (paid > toPay)
                {
                    decimal excessAmount = paid - toPay;
                    var overpayDialog = new OverpaymentDialog(billTotal: toPay, amountReceived: paid,
                        excessAmount: excessAmount, isWalkInCustomer: isWalkIn) { Owner = Window.GetWindow(this) };
                    if (overpayDialog.ShowDialog() != true || overpayDialog.SelectedAction == OverpaymentAction.Cancelled)
                        return;
                    if (overpayDialog.SelectedAction == OverpaymentAction.AddToCredit)
                        addExcessToCredit = true;
                    else
                        changeAmount = Math.Min(overpayDialog.ReturnedAmount, excessAmount);
                }
                else if (paid < toPay)
                {
                    var underpayDialog = new UnderpaymentDialog(billTotal: toPay, amountReceived: paid,
                        remainingAmount: toPay - paid, isWalkIn: isWalkIn) { Owner = Window.GetWindow(this) };
                    if (underpayDialog.ShowDialog() != true || underpayDialog.SelectedAction == UnderpaymentAction.Cancelled)
                        return;

                    if (underpayDialog.SelectedAction == UnderpaymentAction.AdjustSale)
                    {
                        decimal targetNetAmount = paid - existingBalance;
                        if (targetNetAmount < 0)
                        {
                            MessageBox.Show("Cannot adjust sale: Paid amount is less than previous dues.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                            return;
                        }
                        decimal targetNetAfterDiscount = AppConstants.TaxRate > 0
                            ? targetNetAmount / (1 + (AppConstants.TaxRate / 100m))
                            : targetNetAmount;
                        discountValue = (subTotal - targetNetAfterDiscount).RoundCurrency();
                        if (discountValue > subTotal)
                        {
                            MessageBox.Show("Cannot adjust sale: Required discount is greater than subtotal.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                            return;
                        }
                    }
                }

                var result = _saleService.CreateSale(
                    customerId: customerId, items: items, discount: discountValue,
                    paidAmount: paid, changeAmount: changeAmount, addExcessToCredit: addExcessToCredit);

                if (!result.Success || result.Sale == null)
                {
                    MessageBox.Show(result.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (refundOut > 0)
                {
                    var r = _customerService.RecordPayment(customerId, -refundOut, $"Refunded at counter with {result.Sale.InvoiceNo}");
                    if (!r.Success)
                        MessageBox.Show($"The bill was saved, but the refund was not recorded:\n{r.Message}", "Refund", MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                if (printInvoice && !PrintingDisabled)
                    new Helpers.ReceiptPrinter().Print(result.Sale, paid, isWalkIn ? (decimal?)null : existingBalance);

                string msg = $"✔  {result.Sale.InvoiceNo} saved — {(isWalkIn ? "Walk-in" : customerName)}, {result.Sale.NetAmount.FormatRs()}.";
                if (result.Sale.ChangeAmount > 0) msg += $"\nChange to return: {result.Sale.ChangeAmount.FormatRs()}";
                if (addExcessToCredit) msg += $"\n{(paid - toPay).FormatRs()} added to the customer's credit.";
                if (refundOut > 0) msg += $"\n{refundOut.FormatRs()} refunded from credit.";
                ShowSaved(msg);
                FinishBill();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Billing failed: {ex.Message}", "Critical Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The bill on screen is paid: it leaves the list and a fresh bill comes up.</summary>
        private void FinishBill()
        {
            var done = Current;
            _bills.Remove(done);
            var fresh = _bills.FirstOrDefault(b => b.IsEmpty);
            if (fresh == null) { fresh = NewOpenBill(); _bills.Add(fresh); }
            LoadCustomers();
            ShowBill(_bills.IndexOf(fresh));
            SaveOpenBills();
            LoadTodaySales();
            FocusSearch();
        }

        /// <summary>The saved bill is confirmed in green on the line under the search box.</summary>
        private void ShowSaved(string text)
        {
            Say(text.Replace("\n", "   ·   "));
            lblStatus.Foreground = new SolidColorBrush(Color.FromRgb(46, 125, 50));
        }

        private Brush? _statusBrush;

        private void Say(string text)
        {
            if (lblStatus == null) return;
            _statusBrush ??= lblStatus.Foreground;
            lblStatus.Foreground = _statusBrush;
            lblStatus.Text = text;
        }

        private void CmbTransType_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCalculations();

        private void ClearCart_Click(object sender, RoutedEventArgs e)
        {
            if (_cart.Count > 0 &&
                MessageBox.Show("Remove every medicine from this bill?", "Clear bill",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            ClearCart();
        }

        private void ClearCart()
        {
            _cart.Clear();
            txtDiscount.Text = "";
            txtPaidAmount.Text = "";
            UpdateCalculations();
            FocusSearch();
        }

        private void QuickReturn_Click(object sender, RoutedEventArgs e)
        {
            if (this.Parent is Frame frame)
                frame.Navigate(new ReturnsView());
            else if (Window.GetWindow(this) is MainWindow mw)
                mw.MainFrame.Navigate(new ReturnsView());
        }

        private void RecordCustomerPayment_Click(object sender, RoutedEventArgs e)
        {
            if (cmbCustomer.SelectedItem is not Customer customer)
            {
                MessageBox.Show("Please select a customer first.", "Selection Required");
                return;
            }
            if (customer.IsWalkIn)
            {
                MessageBox.Show("Cannot record payment for Walk-in customer.", "Not Allowed");
                return;
            }

            var dialog = new CustomerPaymentDialog(customer);
            if (dialog.ShowDialog() == true)
            {
                // Balances changed: reload them and keep this bill on its customer.
                LoadCustomers();
                ShowBill(_index);
                LoadTodaySales();
            }
        }

        private void CmbPaymentAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (lblPaymentAmount == null) return;
            lblPaymentAmount.Text = cmbPaymentAction.SelectedItem is ComboBoxItem item && item.Tag?.ToString() == "Refunds"
                ? "Amount Refunded to Customer (from their credit)"
                : "Amount Received from Customer";
            UpdateCalculations();
        }

        private void BalanceLabel_MouseDown(object sender, MouseButtonEventArgs e)
        {
            ViewCustomerHistory_Click(sender, e);
        }

        // ================================================================ keys

        /// <summary>
        /// Keys that work anywhere on the sale screen:
        /// F2 search · F9 new bill · PgUp / PgDn previous / next bill · F12 save &amp; print ·
        /// Ctrl+S save · F4 customer · F8 discount · Delete removes the selected line.
        /// </summary>
        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool inList = popupSearch.IsOpen && txtProductSearch.IsKeyboardFocusWithin;
            switch (e.Key)
            {
                case Key.F2:
                    e.Handled = true; txtProductSearch.Focus(); txtProductSearch.SelectAll(); break;
                case Key.F9:
                    e.Handled = true; NewBill(); break;
                case Key.N when Keyboard.Modifiers == ModifierKeys.Control:
                    e.Handled = true; NewBill(); break;
                case Key.PageUp when !inList:
                    e.Handled = true; GoTo(_index - 1); break;
                case Key.PageDown when !inList:
                    e.Handled = true; GoTo(_index + 1); break;
                case Key.F12:
                    e.Handled = true; if (btnSavePrint.IsEnabled) ProcessSale(true); break;
                case Key.S when Keyboard.Modifiers == ModifierKeys.Control:
                    e.Handled = true; if (btnSaveOnly.IsEnabled) ProcessSale(false); break;
                case Key.F4:
                    e.Handled = true; cmbCustomer.Focus(); cmbCustomer.IsDropDownOpen = true; break;
                case Key.F8:
                    e.Handled = true; txtDiscount.Focus(); txtDiscount.SelectAll(); break;
                case Key.Delete when Keyboard.FocusedElement is not TextBox && dgCart.SelectedItem is CartItem line:
                    e.Handled = true; _cart.Remove(line); FocusSearch(); break;
            }
        }
    }
}
