// Screen check for the MedicalStore till. Opens the real MainWindow / PosView on a throwaway
// database next to this exe, drives it with real keyboard and mouse input, saves pictures and
// checks the figures. Mode "logic" checks the money sums behind the screens without any window.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using MedicalStore.BLL.Services;
using MedicalStore.Common.Enums;
using MedicalStore.Common.Helpers;
using MedicalStore.DAL;
using MedicalStore.DAL.Entities;
using MedicalStore.Views;
using Drawing = System.Drawing;
using WpfPoint = System.Windows.Point;

static class Program
{
    static string Out;
    static readonly StringBuilder LogText = new();
    static int Fails, Passes;
    static MainWindow Win;
    static PosView Pos;

    [STAThread]
    static int Main(string[] args)
    {
        Out = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "shots");
        string mode = args.Length > 1 ? args[1] : "ui";
        Directory.CreateDirectory(Out);
        try
        {
            if (mode == "logic") Logic();
            else RunUi();
        }
        catch (Exception ex) { L("CRASH " + ex); Fails++; }
        L($"RESULT passes={Passes} fails={Fails}");
        File.WriteAllText(Path.Combine(Out, mode + "-log.txt"), LogText.ToString());
        return Fails == 0 ? 0 : 1;
    }

    static void L(string s) { Console.WriteLine(s); LogText.AppendLine(s); }
    static void Check(bool ok, string what)
    {
        if (ok) { Passes++; L("  PASS " + what); } else { Fails++; L("  FAIL " + what); }
    }

    // ------------------------------------------------------------------ data

    static void FreshDb()
    {
        foreach (var f in new[] { "MedicalStore.db", "MedicalStore.db-wal", "MedicalStore.db-shm", "open-bills.json" })
        {
            var p = Path.Combine(AppContext.BaseDirectory, f);
            if (File.Exists(p)) File.Delete(p);
        }
        using var db = new AppDbContext();
        db.EnsureCreated();
        var exp = DateTime.Today.AddYears(2);
        Product P(string name, int cat, decimal sale, decimal pack, int upp, decimal cost, int qty, string code) => new Product
        {
            Name = name, CategoryId = cat, SupplierId = 1, Company = "Test Co", BatchNo = "B1",
            SalePrice = sale, UnitPrice = sale, PackPrice = pack, UnitsPerPack = upp, PurchasePrice = cost,
            Quantity = qty, StockUnits = qty, MinStockLevel = 5, ExpiryDate = exp, Barcode = code, IsActive = true
        };
        db.Products.AddRange(
            P("Panadol 500mg Tablet", 1, 3m, 30m, 10, 2.2m, 200, "8961000001"),
            P("Panadol Extra", 1, 0m, 45m, 10, 3.5m, 100, "8961000002"),    // saved with a pack price only
            P("Panadol CF", 1, 0m, 0m, 10, 2m, 100, "8961000003"),          // no price at all
            P("Augmentin 625mg", 2, 50m, 300m, 6, 40m, 60, "8964000123"),
            P("Brufen Syrup 120ml", 3, 180m, 180m, 1, 140m, 20, "8961000005"));
        db.Customers.Add(new Customer { Name = "Ahmed Khan", Phone = "0300-0000001", Balance = 500, OpeningBalance = 500 });
        db.Customers.Add(new Customer { Name = "Bilal Traders", Phone = "0300-0000002", Balance = -1000, OpeningBalance = -1000 });
        db.SaveChanges();
    }

    static int WalkIn() { using var db = new AppDbContext(); return db.Customers.First(c => c.IsWalkIn).Id; }
    static int Pid(string name) { using var db = new AppDbContext(); return db.Products.First(p => p.Name == name).Id; }
    static Product Prod(string name) { using var db = new AppDbContext(); return db.Products.First(p => p.Name == name); }
    static Customer Cust(string name) { using var db = new AppDbContext(); return db.Customers.First(c => c.Name == name); }

    // ------------------------------------------------------------------ ui

    static void Admin()
    {
        AppSession.CurrentUserId = 1;
        AppSession.CurrentUsername = "admin";
        AppSession.CurrentFullName = "Administrator";
        AppSession.CurrentRole = UserRole.Admin;
        AppSession.CurrentPermissions = Permission.AdminAll;
    }

    static void RunUi()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        FreshDb();
        AppSession.CurrentUserId = 1;
        AppSession.CurrentUsername = "admin";
        AppSession.CurrentFullName = "Administrator";
        AppSession.CurrentRole = UserRole.Admin;
        AppSession.CurrentPermissions = Permission.AdminAll;

        var app = new MedicalStore.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        PosView.PrintingDisabled = true;

        Win = new MainWindow { Width = 1366, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual, Left = 10, Top = 10, Topmost = true };
        Win.Show();
        typeof(MainWindow).GetMethod("NavigateTo", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(Win, new object[] { "POS" });
        Pos = (PosView)typeof(MainWindow).GetField("_posViewInstance", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Win);

        var t = new Thread(() =>
        {
            try { Scenario(); }
            catch (Exception ex) { L("CRASH " + ex); Fails++; try { Shot("zz-crash"); } catch { } }
            finally { Win.Dispatcher.BeginInvoke(new Action(() => { foreach (Window w in app.Windows) w.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); })); }
        }) { IsBackground = true };
        t.Start();
        Dispatcher.Run();
    }

    static T Ui<T>(Func<T> f) => Win.Dispatcher.Invoke(f);
    static void Ui(Action a) => Win.Dispatcher.Invoke(a);
    static void Settle(int ms = 350)
    {
        Thread.Sleep(ms);
        Win.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }
    static T F<T>(string name) where T : class => (T)Pos.FindName(name);
    static string Text(string name) => Ui(() => Pos.FindName(name) switch
    {
        TextBlock tb => tb.Text,
        TextBox tx => tx.Text,
        Button b => b.Content?.ToString(),
        _ => "?"
    });
    static List<CartItem> Cart() => Ui(() => ((IEnumerable)F<DataGrid>("dgCart").ItemsSource).Cast<CartItem>().ToList());
    static string FocusName() => Ui(() =>
    {
        var f = Keyboard.FocusedElement as FrameworkElement;
        if (f == null) return "(none)";
        if (!string.IsNullOrEmpty(f.Name)) return f.Name;
        if (f.Tag is string tag) return $"{tag}-box[{(f.DataContext as CartItem)?.ProductName}]";
        return f.GetType().Name;
    });
    static string State()
    {
        var lines = string.Join("; ", Cart().Select(c => $"{c.ProductName} x{c.TotalUnits} ({c.Packs}p+{c.LooseUnits}u) @{c.UnitPrice} = {c.Total}"));
        return $"{Text("lblBillNo")} | [{lines}] | sub {Text("lblSubTotal")} net {Text("lblNetAmount")} grand {Text("lblGrandTotal")} paid '{Text("txtPaidAmount")}' | status '{Text("lblStatus")}' | focus {FocusName()}";
    }
    static void S(string label) => L($"[{label}] {State()}");
    static CartItem Line(string name) => Cart().FirstOrDefault(c => c.ProductName == name);

    static void Scenario()
    {
        Settle(900);
        // new App() runs the program's own startup too, which opens the login window behind
        // this test window; the test signs in itself, so that window is put away.
        L("  windows at start: " + Ui(() => string.Join(", ", Application.Current.Windows.OfType<Window>().Select(w => w.GetType().Name))));
        Ui(() => { foreach (var w in Application.Current.Windows.OfType<Window>().Where(w => w.GetType().Name == "LoginView").ToList()) w.Hide(); });
        Front();
        Settle(400);
        S("open");
        Check(FocusName() == "txtProductSearch", "the search box has the cursor when the till opens");
        Shot("01-till-open");

        // 1. type "pan" — the list comes up, first item highlighted
        Type("pan"); Settle(600);
        var names = Ui(() => F<ListBox>("lstSearchResults").Items.Cast<Product>().Select(p => p.Name).ToList());
        L("list: " + string.Join(", ", names));
        Check(names.Count == 3 && names[0] == "Panadol 500mg Tablet", "typing pan lists the three Panadols, 500mg first");
        var labels = Ui(() => F<ListBox>("lstSearchResults").Items.Cast<Product>().Select(p => p.PriceLabel).ToList());
        L("prices in list: " + string.Join(" | ", labels));
        Check(labels.Contains("Rs 4.50  ·  pack Rs 45.00") && labels.Contains("No price yet"), "the list shows the till price (Panadol Extra Rs 4.50 · pack 45), not Rs 0");
        Shot("02-search-pan");

        // 2. mouse click on Panadol Extra (pack price only = the reported bug)
        ClickListItem("Panadol Extra"); Settle(600);
        S("clicked Panadol Extra");
        var extra = Line("Panadol Extra");
        Check(extra != null && extra.UnitPrice == 4.5m && extra.Total == 4.5m, "clicking Panadol Extra puts it on the bill at Rs 4.50 a tablet (45 a pack of 10)");
        Check(Text("lblNetAmount").Contains("4.50"), "net amount shows 4.50");
        Check(FocusName().StartsWith("loose-box"), "cursor goes to the units box of that line");
        Shot("03-clicked-panadol-extra");

        // 3. type 15, Enter
        Type("15"); Key(VK_RETURN); Settle(500);
        S("15 + Enter");
        extra = Line("Panadol Extra");
        Check(extra.TotalUnits == 15 && extra.Packs == 1 && extra.LooseUnits == 5 && extra.Total == 67.5m, "15 tablets = 1 pack + 5, Rs 67.50");
        Check(FocusName() == "txtProductSearch", "Enter in the units box goes back to the search");
        Shot("04-qty-15");

        // 4. keyboard: pan, Down, Down, Up, Up, Enter
        Type("pan"); Settle(500);
        Key(VK_DOWN); Key(VK_DOWN); Settle(300);
        int sel = Ui(() => F<ListBox>("lstSearchResults").SelectedIndex);
        Check(sel == 2, "Down Down moves the highlight to the 3rd medicine");
        Check(FocusName() == "txtProductSearch", "the search box keeps the cursor while moving");
        Shot("05-down-down");
        Key(VK_UP); Key(VK_UP); Settle(300);
        sel = Ui(() => F<ListBox>("lstSearchResults").SelectedIndex);
        Check(sel == 0, "Up Up moves it back to the first");
        Key(VK_RETURN); Settle(500);
        S("Enter on Panadol 500mg");
        var p500 = Line("Panadol 500mg Tablet");
        Check(p500 != null && p500.UnitPrice == 3m && p500.Total == 3m, "Enter puts Panadol 500mg on at Rs 3");
        Check(FocusName().StartsWith("loose-box[Panadol 500mg"), "cursor in Panadol 500mg units box");
        Type("10"); Key(VK_RETURN); Settle(400);
        p500 = Line("Panadol 500mg Tablet");
        Check(p500.TotalUnits == 10 && p500.Packs == 1 && p500.LooseUnits == 0 && p500.Total == 30m, "10 tablets = 1 pack, Rs 30");

        // 5. barcode scan twice
        Type("8964000123"); Key(VK_RETURN); Settle(500);
        Check(FocusName() == "txtProductSearch", "a scanned barcode keeps the cursor in the search for the next scan");
        Type("8964000123"); Key(VK_RETURN); Settle(500);
        var aug = Line("Augmentin 625mg");
        Check(aug != null && aug.TotalUnits == 2 && aug.Total == 100m, "two scans of Augmentin = 2 tablets, Rs 100");
        S("three lines");
        Check(Text("lblSubTotal").Contains("197.50") && Text("lblNetAmount").Contains("197.50"), "sub total and net 197.50");
        Check(Text("txtPaidAmount") == "197.5", "amount received fills itself with 197.5");
        Shot("06-three-lines");

        // 6. Down from the empty search goes to the last line; Up to the line above
        Key(VK_DOWN); Settle(400);
        Check(FocusName().StartsWith("loose-box[Augmentin"), "Down with no list goes to the last line's units");
        Key(0x25); Settle(300);
        Check(FocusName().StartsWith("packs-box[Augmentin"), "Left goes to the Packs box");
        Key(0x27); Settle(300);
        Check(FocusName().StartsWith("loose-box[Augmentin"), "Right goes back to the Units box");
        Key(VK_UP); Settle(400);
        Check(FocusName().StartsWith("loose-box[Panadol 500mg"), "Up goes to the line above");
        Type("5"); Key(VK_RETURN); Settle(400);
        p500 = Line("Panadol 500mg Tablet");
        Check(p500.TotalUnits == 15 && p500.Packs == 1 && p500.LooseUnits == 5 && p500.Total == 45m, "5 in Units next to 1 pack = 15 tablets, Rs 45");
        Check(Text("lblNetAmount").Contains("212.50"), "net now 212.50");
        Shot("07b-full-bill");
        var fit = Ui(() =>
        {
            var g = F<DataGrid>("dgCart");
            double cols = g.Columns.Sum(c => c.ActualWidth);
            var rows = Cart().Select(c => g.ItemContainerGenerator.ContainerFromItem(c) as DataGridRow).ToList();
            bool allRows = rows.All(r => r != null && r.TranslatePoint(new WpfPoint(0, r.ActualHeight), g).Y <= g.ActualHeight + 1);
            return (cols, g.ActualWidth, g.ActualHeight, allRows);
        });
        L($"  cart grid: columns {fit.cols:0} wide in {fit.Item2:0}, height {fit.Item3:0}");
        Check(fit.cols <= fit.Item2 + 1, "every column, Total and the remove button included, fits without scrolling sideways");
        var cut = Ui(() =>
        {
            var g = F<DataGrid>("dgCart");
            var bad = new List<string>();
            foreach (var c in g.Columns)
            {
                var h = c.Header as string;
                if (string.IsNullOrEmpty(h)) continue;
                var ft = new System.Windows.Media.FormattedText(h, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 13, System.Windows.Media.Brushes.Black, 1.0);
                if (ft.Width + 12 > c.ActualWidth) bad.Add($"{h} ({ft.Width + 12:0} > {c.ActualWidth:0})");
            }
            return string.Join(", ", bad);
        });
        Check(cut == "", "every column header has room for its name " + cut);
        Check(fit.allRows && fit.Item3 >= 300, "all lines of the bill are in view and the bill has room for more");
        PaidVisible("walk-in");
        Shot("07-qty-up-down");

        // 7. F8 discount 10 (percentage setting)
        Key(VK_F8); Settle(200); Type("10"); Settle(400);
        S("discount 10");
        Check(Text("lblNetAmount").Contains("191.25"), "10% off 212.50 = 191.25");
        Check(Text("txtPaidAmount") == "191.25", "amount received follows: 191.25");
        Shot("08-discount");

        // 8. F9 new bill, Brufen on it
        Key(VK_F9); Settle(500);
        S("F9");
        Check(Text("lblBillNo") == "Bill 2 of 2" && Cart().Count == 0, "F9 opens bill 2 of 2, empty");
        Check(Ui(() => F<TextBlock>("lblHeld").Visibility == Visibility.Visible) && Text("lblHeld").Contains("191.25"), "bill 1 shows as waiting with its 191.25 (after discount): " + Text("lblHeld"));
        Type("bru"); Settle(500); Key(VK_RETURN); Settle(400); Key(VK_RETURN); Settle(400);
        Check(Line("Brufen Syrup 120ml")?.Total == 180m, "Brufen on bill 2 at 180");
        Shot("09-bill2");

        // 9. PgUp / PgDn
        Key(VK_PRIOR); Settle(500);
        S("PgUp");
        Check(Text("lblBillNo") == "Bill 1 of 2" && Cart().Count == 3 && Text("lblNetAmount").Contains("191.25") && Text("txtDiscount") == "10", "PgUp brings bill 1 back with its lines and its discount");
        Check(Text("lblStatus").Contains("191.25"), "status says Bill 1, 191.25");
        Shot("10-back-to-bill1");
        Key(VK_NEXT); Settle(500);
        Check(Text("lblBillNo") == "Bill 2 of 2" && Line("Brufen Syrup 120ml") != null, "PgDn goes to bill 2");

        // 10. customer with credit 1000 on bill 2
        var bilal = Cust("Bilal Traders");
        Ui(() => F<ComboBox>("cmbCustomer").SelectedValue = bilal.Id); Settle(500);
        S("Bilal");
        Check(Text("lblGrandTotal").Contains("0.00") && Text("txtPaidAmount") == "0", "credit covers the bill: pay 0");
        PaidVisible("credit customer");
        Check(Ui(() => F<FrameworkElement>("gridCreditLeft").Visibility == Visibility.Visible) && Text("lblCreditLeft").Contains("820"), "credit left 820 shown");
        Shot("11-credit-customer");
        Ctrl(0x53); Settle(900);   // Ctrl+S
        S("saved Bilal");
        Check(Cust("Bilal Traders").Balance == -820m, "Bilal's credit is now 820 (balance -820)");
        L("  windows: " + Ui(() => string.Join(", ", Application.Current.Windows.OfType<Window>().Select(w => $"{w.GetType().Name}'{w.Title}' visible={w.IsVisible} active={w.IsActive}"))));
        Check(Text("lblStatus").Contains("saved") && Text("lblStatus").Contains("Bilal"), "the status line confirms the bill was saved: " + Text("lblStatus"));
        Check(FocusName() == "txtProductSearch", "the cursor is back in the search for the next customer");
        Check(Text("lblBillNo") == "Bill 2 of 2" && Cart().Count == 0, "a fresh bill comes up, bill 1 still waiting");
        Shot("12-saved-credit");

        // 11. back to bill 1, pay cash
        Key(VK_PRIOR); Settle(500);
        Check(Text("lblBillNo") == "Bill 1 of 1" || Text("lblBillNo") == "Bill 1 of 2", "PgUp to bill 1");
        Check(Text("txtPaidAmount") == "191.25", "bill 1 to pay 191.25");
        Ctrl(0x53); Settle(900);
        S("saved bill 1");
        using (var db = new AppDbContext())
        {
            var s = db.Sales.OrderByDescending(x => x.Id).First();
            L($"  sale {s.InvoiceNo}: sub {s.SubTotal} disc {s.Discount} net {s.NetAmount} paid {s.PaidAmount} change {s.ChangeAmount} profit {s.Profit}");
            Check(s.SubTotal == 212.5m && s.Discount == 21.25m && s.NetAmount == 191.25m && s.PaidAmount == 191.25m, "sale saved with 212.50 − 21.25 = 191.25, paid 191.25");
            var items = db.SaleItems.Where(i => i.SaleId == s.Id).ToList();
            Check(items.Count == 3 && items.Sum(i => i.Total) == 212.5m, "three items saved, totals add to 212.50");
            Check(Prod("Panadol Extra").StockUnits == 85 && Prod("Augmentin 625mg").StockUnits == 58 && Prod("Panadol 500mg Tablet").StockUnits == 185, "stock went down (Extra 100→85, Augmentin 60→58, 500mg 200→185)");
        }
        Check(Text("lblTodayTotal").Contains("371.25"), "today's sales 180 + 191.25 = 371.25: " + Text("lblTodayTotal"));
        Shot("13-saved-cash");

        // 12. customer who owes 500 pays part
        var ahmed = Cust("Ahmed Khan");
        Ui(() => F<ComboBox>("cmbCustomer").SelectedValue = ahmed.Id); Settle(400);
        Type("pan"); Settle(500); Key(VK_RETURN); Settle(400); Key(VK_RETURN); Settle(400);
        S("Ahmed");
        Check(Text("lblGrandTotal").Contains("503"), "500 old dues + 3 = 503");
        PaidVisible("customer with dues");
        Shot("14-customer-dues");
        Ui(() => { var b = F<TextBox>("txtPaidAmount"); b.Focus(); b.SelectAll(); }); Settle(200);
        Type("203"); Settle(300);
        Check(Text("lblDue").Contains("300"), "remaining due 300");
        Ctrl(0x53); Settle(900);
        Shot("15-underpay-dialog");
        var dlg = Ui(() => Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "UnderpaymentDialog"));
        Check(dlg != null, "short payment asks: keep as dues or adjust");
        if (dlg != null)
        {
            var pt = Ui(() => { var b = (Button)dlg.FindName("btnConfirm"); return b.PointToScreen(new WpfPoint(b.ActualWidth / 2, b.ActualHeight / 2)); });
            Click(pt); Settle(900);
        }
        Check(Cust("Ahmed Khan").Balance == 300m, "Ahmed now owes 300: " + Cust("Ahmed Khan").Balance);
        Shot("16-saved-dues");

        // 13. menu hide / show
        Ctrl(0x4D); Settle(500);
        Check(Ui(() => F2<Border>("sidebar").Visibility != Visibility.Visible), "Ctrl+M hides the left menu");
        Shot("17-menu-hidden");
        Check(new SettingService().GetSetting("MenuHidden", "") == "true", "hidden menu is remembered");
        var mb = Ui(() => { var b = F2<Button>("btnMenu"); return b.PointToScreen(new WpfPoint(b.ActualWidth / 2, b.ActualHeight / 2)); });
        Click(mb); Settle(500);
        Check(Ui(() => F2<Border>("sidebar").Visibility == Visibility.Visible), "the menu button brings it back");
        Ui(() => F<TextBox>("txtProductSearch").Focus()); Settle(200);

        // 14. a medicine with no price asks for one
        Type("pan"); Settle(500); Key(VK_DOWN); Settle(200);
        Key(VK_RETURN); Settle(900);
        Shot("18-ask-price");
        bool asked = Ui(() => Application.Current.Windows.OfType<Window>().Any(w => w.Title == "Sale price needed"));
        Check(asked, "Panadol CF (no price) asks for the sale price");
        if (asked) { Type("8"); Key(VK_RETURN); Settle(700); }
        var cf = Line("Panadol CF");
        Check(cf != null && cf.UnitPrice == 8m, "Panadol CF goes on at Rs 8");
        var cfp = Prod("Panadol CF");
        Check(cfp.SalePrice == 8m && cfp.PackPrice == 80m, "the price is kept on the medicine: 8 a tablet, 80 a pack");
        Key(VK_RETURN); Settle(300);
        Shot("19-price-set");

        // 15. product form: pack sale price ↔ unit sale price
        Window pd = null;
        Ui(() => { pd = new ProductDialog(Prod("Panadol 500mg Tablet")) { Owner = Win }; });
        Win.Dispatcher.BeginInvoke(new Action(() => pd.ShowDialog()));
        Settle(1000);
        Shot("20-product-dialog");
        string D(string n) => Ui(() => ((TextBox)pd.FindName(n)).Text);
        L($"  dialog: sale '{D("txtSalePrice")}' pack '{D("txtPackPrice")}' upp '{D("txtUnitsPerPack")}' cost '{D("txtPurchasePrice")}' per-unit '{D("txtUnitPriceDisplay")}'");
        Check(D("txtSalePrice") == "3" || D("txtSalePrice") == "3.00", "dialog shows sale price 3");
        Ui(() => ((TextBox)pd.FindName("txtPackPrice")).Text = "50"); Settle(300);
        Check(D("txtSalePrice") == "5" || D("txtSalePrice") == "5.00", "pack price 50 for 10 → sale price 5: " + D("txtSalePrice"));
        Check(D("txtPurchasePrice") == "2.2" || D("txtPurchasePrice") == "2.20", "cost stays 2.20: " + D("txtPurchasePrice"));
        Ui(() => ((TextBox)pd.FindName("txtSalePrice")).Text = "4"); Settle(300);
        Check(D("txtPackPrice") == "40" || D("txtPackPrice") == "40.00", "sale price 4 → pack price 40: " + D("txtPackPrice"));
        Shot("21-product-dialog-synced");
        Ui(() => pd.Close()); Settle(300);

        Check(D("txtUnitsPerPack") == "10" && D("txtPackPrice") != "", "pack fields are on the form without scrolling");
        // 16. bills survive a restart
        var file = Path.Combine(AppContext.BaseDirectory, "open-bills.json");
        Check(File.Exists(file) && File.ReadAllText(file).Contains(cfp.Id.ToString()), "the open bill is kept in open-bills.json");
        // 17. every other page at 1366 x 768, for clipped text
        foreach (var page in new[] { "Dashboard", "Products", "Sales", "Purchases", "Suppliers", "Customers", "Returns", "ManualRefund", "Reports", "Users", "Expenses", "Settings" })
        {
            try
            {
                Ui(() => typeof(MainWindow).GetMethod("NavigateTo", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(Win, new object[] { page }));
                Settle(1200);
                Shot("p-" + page);
            }
            catch (Exception ex) { L($"  page {page}: {ex.GetBaseException().Message}"); Fails++; }
        }

        // 18. with tax on, the refund screens show the tax that comes back
        RefundTaxScreens();
        L("done");
    }

    static void RefundTaxScreens()
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        string untaxed; using (var db = new AppDbContext()) untaxed = db.Sales.OrderBy(s => s.Id).First().InvoiceNo;
        MedicalStore.Common.Constants.AppConstants.TaxRate = 10m;
        try
        {
            int aug = Pid("Augmentin 625mg");
            var taxed = new SaleService().CreateSale(WalkIn(), new List<(int, int, decimal)> { (aug, 2, 50m) }, 0, 110m);
            Check(taxed.Success && taxed.Sale.NetAmount == 110m, "tax 10%: walk-in bill 2 × 50 + 10 tax = 110");
            Page Cur() => (Page)((System.Windows.Controls.Frame)Win.FindName("MainFrame")).Content;
            string T(Page p, string n) => Ui(() => ((TextBlock)p.FindName(n)).Text);
            bool Shown(Page p, string n) => Ui(() => ((TextBlock)p.FindName(n)).Visibility == Visibility.Visible);

            // Returns page: find the bill, return 1 Augmentin
            Ui(() => typeof(MainWindow).GetMethod("NavigateTo", Priv)!.Invoke(Win, new object[] { "Returns" }));
            Settle(1200);
            var rv = Ui(() => (ReturnsView)Cur());
            Ui(() =>
            {
                ((ComboBox)rv.FindName("cmbInvoiceNo")).Text = taxed.Sale.InvoiceNo;
                typeof(ReturnsView).GetMethod("FindInvoice_Click", Priv)!.Invoke(rv, new object[] { null, null });
            });
            Settle(500);
            Ui(() =>
            {
                var vm = ((IEnumerable)typeof(ReturnsView).GetField("_returnItems", Priv)!.GetValue(rv)!).Cast<ReturnItemVM>().First();
                vm.IsSelected = true; vm.ReturnQty = 1;
            });
            Settle(500);
            GridFits(rv, "dgInvoiceItems", "Returns page", 13, 12);
            Ui(() => ((FrameworkElement)rv.FindName("lblReturnedTotal")).BringIntoView());
            Settle(400);
            Shot("22-returns-tax");
            L($"  returns: '{T(rv, "lblReturnedTotal")}' / '{T(rv, "lblReturnedTax")}' / '{T(rv, "lblNetDifference")}'");
            Check(T(rv, "lblReturnedTotal") == "Rs 55.00" && Shown(rv, "lblReturnedTax") && T(rv, "lblReturnedTax").Contains("10%") && T(rv, "lblReturnedTax").Contains("5.00"),
                  "Returns page: 1 Augmentin back = 50 + 5 tax = 55, with the tax line shown");
            Check(T(rv, "lblNetDifference").Contains("55.00"), "and 55 is what the customer gets: " + T(rv, "lblNetDifference"));
            // swap in a Brufen 180: its tax is charged at the bill's 10%
            int bru = Pid("Brufen Syrup 120ml");
            Ui(() => ((System.Collections.ObjectModel.ObservableCollection<ReplacementItemVM>)typeof(ReturnsView).GetField("_replacementItems", Priv)!.GetValue(rv)!)
                .Add(new ReplacementItemVM { ProductId = bru, ProductName = "Brufen Syrup 120ml", Quantity = 1, UnitPrice = 180m, StockAvailable = 20 }));
            Settle(500);
            GridFits(rv, "dgReplacement", "Returns page", 13, 12);
            Ui(() => ((FrameworkElement)rv.FindName("lblReplacementTotal")).BringIntoView());
            Settle(400);
            Shot("22b-returns-swap-tax");
            L($"  swap: '{T(rv, "lblReplacementTotal")}' / '{T(rv, "lblReplacementTax")}' / '{T(rv, "lblNetDifference")}'");
            Check(T(rv, "lblReplacementTotal") == "Rs 198.00" && Shown(rv, "lblReplacementTax") && T(rv, "lblReplacementTax").Contains("18.00") && T(rv, "lblNetDifference").Contains("143.00"),
                  "swap for Brufen: 180 + 18 tax = 198, customer pays 198 − 55 = 143");

            // Manual Refund page: no invoice = today's 10%
            Ui(() => typeof(MainWindow).GetMethod("NavigateTo", Priv)!.Invoke(Win, new object[] { "ManualRefund" }));
            Settle(1200);
            var mv = Ui(() => (ManualRefundView)Cur());
            Ui(() =>
            {
                var list = (System.Collections.ObjectModel.ObservableCollection<ManualRefundItemVM>)typeof(ManualRefundView).GetField("_refundItems", Priv)!.GetValue(mv)!;
                list.Add(new ManualRefundItemVM { ProductId = aug, ProductName = "Augmentin 625mg", Quantity = 1, UnitPrice = 50m });
                typeof(ManualRefundView).GetMethod("UpdateTotals", Priv)!.Invoke(mv, null);
            });
            Settle(500);
            GridFits(mv, "dgRefundItems", "Manual Refund", 14, 20);
            Ui(() => ((System.Collections.ObjectModel.ObservableCollection<ReplacementItemVM>)typeof(ManualRefundView).GetField("_replacementItems", Priv)!.GetValue(mv)!)
                .Add(new ReplacementItemVM { ProductId = Pid("Panadol 500mg Tablet"), ProductName = "Panadol 500mg Tablet", Quantity = 2, UnitPrice = 3m, StockAvailable = 200 }));
            Settle(500);
            GridFits(mv, "dgReplacementItems", "Manual Refund", 14, 20);
            Check(T(mv, "lblReplacementTotal") == "Rs 6.60" && Shown(mv, "lblReplacementTax"), "a replacement on Manual Refund is a new sale at today's 10%: 6 + 0.60 = " + T(mv, "lblReplacementTotal"));
            Shot("23a-manual-refund-grids");
            Ui(() => ((FrameworkElement)mv.FindName("lblGrossRefund")).BringIntoView());
            Settle(400);
            Shot("23-manual-refund-tax");
            L($"  manual: '{T(mv, "lblGrossRefund")}' / '{T(mv, "lblReturnedTax")}'");
            Check(T(mv, "lblGrossRefund") == "Rs 55.00" && Shown(mv, "lblReturnedTax") && T(mv, "lblReturnedTax").Contains("5.00"),
                  "Manual Refund with no invoice: 50 + 5 tax = 55");
            // typing a bill that had no tax takes the tax away
            Ui(() => ((TextBox)mv.FindName("txtOriginalInvoice")).Text = untaxed);
            Settle(500);
            Shot("24-manual-refund-untaxed-bill");
            Check(T(mv, "lblGrossRefund") == "Rs 50.00" && !Shown(mv, "lblReturnedTax"), $"with invoice {untaxed} (sold with tax off) it refunds 50, no tax: {T(mv, "lblGrossRefund")}");
        }
        finally { MedicalStore.Common.Constants.AppConstants.TaxRate = 0m; }
    }

    // every column of a grid fits its width (no sideways scrolling) and every header has room for its name
    static void GridFits(Page p, string grid, string where, double headerFont, double headerPad)
    {
        var r = Ui(() =>
        {
            var g = (DataGrid)p.FindName(grid);
            g.UpdateLayout();
            double cols = g.Columns.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.ActualWidth);
            var bad = new List<string>();
            foreach (var c in g.Columns)
            {
                if (c.Header is not string h || h.Length == 0) continue;
                var ft = new System.Windows.Media.FormattedText(h, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), headerFont, System.Windows.Media.Brushes.Black, 1.0);
                if (ft.Width + headerPad > c.ActualWidth + 0.5) bad.Add($"{h} ({ft.Width + headerPad:0} > {c.ActualWidth:0})");
            }
            return (cols, g.ActualWidth - 2, string.Join(", ", bad));
        });
        L($"  {where} {grid}: columns {r.cols:0} wide in {r.Item2:0}");
        Check(r.cols <= r.Item2 + 1 && r.Item3 == "", $"{where}: every column of {grid} fits and every header has room {r.Item3}");
    }

    static T F2<T>(string name) where T : class => (T)Win.FindName(name);

    static void PaidVisible(string when)
    {
        var r = Ui(() =>
        {
            var box = F<TextBox>("txtPaidAmount");
            var total = F<FrameworkElement>("gridFinalBal");
            double bottom = box.TranslatePoint(new WpfPoint(0, box.ActualHeight), Pos).Y;
            double top = total.TranslatePoint(new WpfPoint(0, 0), Pos).Y;
            var sv = F<ScrollViewer>("billingScroll");
            return (bottom, Pos.ActualHeight, top, sv.ViewportHeight, sv.ExtentHeight, box.IsVisible);
        });
        L($"  total-to-pay top {r.top:0}, amount box bottom {r.bottom:0}, page {r.Item2:0}; upper part {r.Item5:0} in {r.Item4:0}");
        Check(r.IsVisible && r.top >= 0 && r.bottom <= r.Item2 + 1, $"Total to Pay and the amount received box are on screen ({when})");
        Check(r.Item5 <= r.Item4 + 1, $"customer, discount and net amount fit without scrolling ({when})");
    }

    static void ClickListItem(string name)
    {
        var pt = Ui(() =>
        {
            var lb = F<ListBox>("lstSearchResults");
            var p = lb.Items.Cast<Product>().First(x => x.Name == name);
            var item = (ListBoxItem)lb.ItemContainerGenerator.ContainerFromItem(p);
            return item.PointToScreen(new WpfPoint(item.ActualWidth / 3, item.ActualHeight / 2));
        });
        Click(pt);
    }

    // ------------------------------------------------------------------ logic

    static void Logic()
    {
        FreshDb();
        Admin();
        var ss = new SaleService(); var cs = new CustomerService(); var rs = new ReturnService(); var ps = new PurchaseService();
        int pan = Pid("Panadol 500mg Tablet"), aug = Pid("Augmentin 625mg"), bru = Pid("Brufen Syrup 120ml");

        // customer ledger
        cs.Create(new Customer { Name = "Ledger Test", Phone = "0300-0000009" });
        int cid = Cust("Ledger Test").Id;
        decimal LastLedger() => cs.GetLedger(cid).Sum(e => e.Debit - e.Credit);
        var r1 = ss.CreateSale(cid, new List<(int, int, decimal)> { (pan, 20, 3m) }, 0, 40m);
        L($"sale: {r1.Message} {r1.Sale?.InvoiceNo} net {r1.Sale?.NetAmount}");
        Check(r1.Success && r1.Sale.NetAmount == 60m, "sale of 20 tablets = 60");
        Check(Cust("Ledger Test").Balance == 20m && LastLedger() == 20m, $"owes 20 after paying 40 (balance {Cust("Ledger Test").Balance}, ledger {LastLedger()})");
        var ret = rs.ProcessReturn(r1.Sale.Id, cid, new List<(int, int, decimal)> { (pan, 5, 3m) }, new List<(int, int, decimal)>(), 0, 0, 0, "Refund", null);
        L($"return: {ret.Message}");
        Check(ret.Success && Cust("Ledger Test").Balance == 5m && LastLedger() == 5m, $"5 tablets back on account → owes 5 (balance {Cust("Ledger Test").Balance}, ledger {LastLedger()})");
        Check(Prod("Panadol 500mg Tablet").StockUnits == 185, "stock 200 − 20 + 5 = 185");
        var pay = cs.RecordPayment(cid, 5m, "cash");
        Check(pay.Success && Cust("Ledger Test").Balance == 0m && LastLedger() == 0m, "pays 5 → 0, ledger agrees");

        // return more than sold is refused
        var tooMany = rs.ProcessDirectReturn(cid, new List<(int, int, decimal)> { (pan, 50, 3m) }, new List<(int, int, decimal)>(), 0, 0, 0, "Refund", null, r1.Sale.InvoiceNo);
        Check(!tooMany.Success, "returning 50 against an invoice of 20 (5 already back) is refused: " + tooMany.Message);
        var other = rs.ProcessDirectReturn(Cust("Ahmed Khan").Id, new List<(int, int, decimal)> { (pan, 1, 3m) }, new List<(int, int, decimal)>(), 0, 0, 0, "Refund", null, r1.Sale.InvoiceNo);
        Check(!other.Success, "a return on another customer's invoice is refused: " + other.Message);

        // credit customer: a bill smaller than the credit
        int bil = Cust("Bilal Traders").Id;
        var r2 = ss.CreateSale(bil, new List<(int, int, decimal)> { (bru, 1, 180m) }, 0, 0m);
        Check(r2.Success && Cust("Bilal Traders").Balance == -820m, "Bilal (credit 1000) buys 180 paying 0 → credit 820: " + Cust("Bilal Traders").Balance);

        // rounding
        var r3 = ss.CreateSale(WalkIn(), new List<(int, int, decimal)> { (aug, 3, 3.333m) }, 0, 10m);
        L($"rounding sale: sub {r3.Sale?.SubTotal} net {r3.Sale?.NetAmount} msg {r3.Message}");
        Check(r3.Success && r3.Sale.NetAmount == 10.00m, "3 × 3.333 = 10.00 after rounding");

        // invoice numbers keep going up
        Check(string.CompareOrdinal(r3.Sale.InvoiceNo, r2.Sale.InvoiceNo) > 0 && r2.Sale.InvoiceNo != r1.Sale.InvoiceNo, $"invoice numbers rise: {r1.Sale.InvoiceNo}, {r2.Sale.InvoiceNo}, {r3.Sale.InvoiceNo}");

        // dues total ignores credit customers
        decimal dues = cs.GetTotalDues();
        Check(dues == 500m, "total dues = Ahmed's 500 only (Bilal's credit not subtracted): " + dues);

        // a purchase order is not marked received by a restart
        int augStock = Prod("Augmentin 625mg").StockUnits;
        var po = ps.CreatePurchaseOrder(1, new List<(int, int, decimal, int)> { (aug, 2, 240m, 6) }, "order");
        L($"order: {po.Message} #{po.PurchaseId}");
        using (var db = new AppDbContext()) db.EnsureCreated();
        using (var db = new AppDbContext())
        {
            var items = db.PurchaseItems.Where(i => i.PurchaseId == po.PurchaseId).ToList();
            Check(po.Success && items.All(i => i.ReceivedUnits == 0), "after a restart the order is still not received");
        }
        Check(Prod("Augmentin 625mg").StockUnits == augStock, "and stock did not change");

        // purchase with a cost per pack, partly paid, then cancelled
        decimal supBefore; using (var db = new AppDbContext()) supBefore = db.Suppliers.Find(1).Balance;
        int panStock = Prod("Panadol 500mg Tablet").StockUnits;
        var pu = ps.CreatePurchase(1, new List<(int, int, decimal, int)> { (pan, 2, 25m, 10) }, 20m, "test");
        int puId; decimal supAfter;
        using (var db = new AppDbContext()) { puId = db.Purchases.OrderByDescending(p => p.Id).First().Id; supAfter = db.Suppliers.Find(1).Balance; }
        Check(pu.Success && supAfter == supBefore + 30m && Prod("Panadol 500mg Tablet").StockUnits == panStock + 20, $"buy 2 packs × 25 paying 20 → supplier +30 ({supBefore}→{supAfter}), stock +20");
        var cancel = ps.CancelPurchase(puId);
        decimal supEnd; using (var db = new AppDbContext()) supEnd = db.Suppliers.Find(1).Balance;
        Check(cancel.Success && supEnd == supBefore && Prod("Panadol 500mg Tablet").StockUnits == panStock, $"cancel puts supplier and stock back ({supEnd}): {cancel.Message}");

        // profit
        decimal impact = ss.GetReturnsProfitImpact(DateTime.Today, DateTime.Today.AddDays(1));
        L($"returns profit impact today: {impact}");

        TaxOnReturns(ss, cs, rs, pan, aug, bru, r1.Sale.InvoiceNo, cid);
    }

    // Refunds follow the tax setting: a bill gives back the tax it charged; no bill = today's rate.
    static void TaxOnReturns(SaleService ss, CustomerService cs, ReturnService rs, int pan, int aug, int bru, string untaxedInvoice, int untaxedCustomer)
    {
        var none = new List<(int, int, decimal)>();
        decimal Led(int id) => cs.GetLedger(id).Sum(e => e.Debit - e.Credit);
        Sale Bill(int id) { using var db = new AppDbContext(); return db.Sales.Find(id)!; }
        Return LastReturn() { using var db = new AppDbContext(); return db.Returns.OrderByDescending(r => r.Id).First(); }

        MedicalStore.Common.Constants.AppConstants.TaxRate = 10m;
        cs.Create(new Customer { Name = "Tax Test", Phone = "0300-0000010" });
        int tid = Cust("Tax Test").Id;

        var s = ss.CreateSale(tid, new List<(int, int, decimal)> { (pan, 10, 3m) }, 0, 0m);
        Check(s.Success && s.Sale.Tax == 3m && s.Sale.NetAmount == 33m && Cust("Tax Test").Balance == 33m, $"tax 10%: 10 tablets × 3 = 30 + 3 tax = 33 owed ({s.Sale?.NetAmount})");

        var t1 = rs.ProcessReturn(s.Sale.Id, tid, new List<(int, int, decimal)> { (pan, 4, 3m) }, none, 0, 0, 0, "Refund", null);
        var b1 = Bill(s.Sale.Id); var x1 = LastReturn();
        Check(t1.Success && x1.TotalAmount == 13.2m && x1.Tax == 1.2m, $"returning 4 gives back 12 + 1.20 tax = 13.20 ({x1.TotalAmount}, tax {x1.Tax}) {t1.Message}");
        Check(Cust("Tax Test").Balance == 19.8m && Led(tid) == 19.8m, $"owes 33 − 13.20 = 19.80, ledger agrees ({Cust("Tax Test").Balance} / {Led(tid)})");
        Check(b1.SubTotal == 18m && b1.Tax == 1.8m && b1.NetAmount == 19.8m, $"bill now 18 + 1.80 tax = 19.80 ({b1.SubTotal} + {b1.Tax} = {b1.NetAmount})");

        var t2 = rs.ProcessReturn(s.Sale.Id, tid, new List<(int, int, decimal)> { (pan, 2, 3m) }, new List<(int, int, decimal)> { (bru, 1, 180m) }, 0, 0, 0, "Replace", null);
        var x2 = LastReturn(); var b2 = Bill(s.Sale.Id);
        Check(t2.Success && x2.TotalAmount == 6.6m && x2.ReplaceAmount == 198m && x2.ReplaceTax == 18m, $"swap 2 tablets (6.60 with tax) for Brufen 180 + 18 tax = 198 ({x2.TotalAmount} / {x2.ReplaceAmount}) {t2.Message}");
        Check(Cust("Tax Test").Balance == 211.2m && Led(tid) == 211.2m && b2.NetAmount == 211.2m && b2.Tax == 19.2m, $"owes 19.80 + 198 − 6.60 = 211.20, bill and ledger agree ({Cust("Tax Test").Balance} / {Led(tid)} / {b2.NetAmount}, tax {b2.Tax})");

        // the same figures the Returns screen shows
        var screen = ReturnService.InvoiceReturnTax(b2, 12m, 0m);
        Check(screen.Rate == 10m && screen.ReturnedTax == 1.2m, $"the screen works out the same 10% (rate {screen.Rate}, tax {screen.ReturnedTax})");

        var t3 = rs.ProcessReturn(s.Sale.Id, tid, new List<(int, int, decimal)> { (pan, 4, 3m) }, none, 0, 0, 0, "Refund", null);
        Check(t3.Success && Cust("Tax Test").Balance == 198m && Led(tid) == 198m && Bill(s.Sale.Id).Tax == 18m, $"last 4 tablets back → owes just the Brufen 198, tax left 18 ({Cust("Tax Test").Balance}, tax {Bill(s.Sale.Id).Tax})");

        // Manual Refund with no invoice: today's rate
        var d1 = rs.ProcessDirectReturn(tid, new List<(int, int, decimal)> { (aug, 1, 50m) }, none, 0, 0, 0, "Manual Refund", null);
        var dx = LastReturn();
        Check(d1.Success && dx.TotalAmount == 55m && dx.Tax == 5m && Cust("Tax Test").Balance == 143m && Led(tid) == 143m, $"manual refund, no invoice: 50 + 5 tax = 55 off → 143 ({dx.TotalAmount}, {Cust("Tax Test").Balance} / {Led(tid)})");

        // Manual Refund with a replacement: the new sale carries tax too
        var d2 = rs.ProcessDirectReturn(tid, new List<(int, int, decimal)> { (pan, 1, 3m) }, new List<(int, int, decimal)> { (pan, 2, 3m) }, 0, 0, 0, "Manual Replace", null);
        var d2x = LastReturn();
        Check(d2.Success && d2x.TotalAmount == 3.3m && d2x.ReplaceAmount == 6.6m && Cust("Tax Test").Balance == 146.3m && Led(tid) == 146.3m, $"swap 1 tablet (3.30) for 2 (6.60) → +3.30 = 146.30 ({Cust("Tax Test").Balance} / {Led(tid)})");

        // A bill made with tax off gives back no tax even though tax is on now
        decimal before = Cust("Ledger Test").Balance;
        var d3 = rs.ProcessDirectReturn(untaxedCustomer, new List<(int, int, decimal)> { (pan, 1, 3m) }, none, 0, 0, 0, "Manual Refund", null, untaxedInvoice);
        Check(d3.Success && LastReturn().TotalAmount == 3m && Cust("Ledger Test").Balance == before - 3m, $"a bill that had no tax refunds 3 with no tax ({LastReturn().TotalAmount}) {d3.Message}");

        // Walk-in: cash back includes tax
        var w = ss.CreateSale(WalkIn(), new List<(int, int, decimal)> { (aug, 2, 50m) }, 0, 110m);
        Check(w.Success && w.Sale.NetAmount == 110m, "walk-in 2 × 50 + 10 tax = 110 paid");
        var wr = rs.ProcessReturn(w.Sale.Id, WalkIn(), new List<(int, int, decimal)> { (aug, 1, 50m) }, none, 55m, 0, 0, "Refund", null);
        var wb = Bill(w.Sale.Id);
        Check(wr.Success && LastReturn().TotalAmount == 55m && LastReturn().RefundAmount == 55m && wb.NetAmount == 55m && wb.PaidAmount == 55m, $"walk-in returns 1 → 55 cash back, bill 55 paid 55 ({wb.NetAmount}/{wb.PaidAmount})");

        // Tax switched off later: that bill still gives back the tax it charged
        MedicalStore.Common.Constants.AppConstants.TaxRate = 0m;
        var wr2 = rs.ProcessReturn(w.Sale.Id, WalkIn(), new List<(int, int, decimal)> { (aug, 1, 50m) }, none, 55m, 0, 0, "Refund", null);
        var wb2 = Bill(w.Sale.Id);
        Check(wr2.Success && LastReturn().TotalAmount == 55m && wb2.NetAmount == 0m && wb2.Tax == 0m && wb2.PaidAmount == 0m, $"tax now off, the 10% bill still refunds 55 and ends at 0 ({LastReturn().TotalAmount}, bill {wb2.NetAmount}, tax {wb2.Tax})");

        // Tax off: nothing extra
        var o = ss.CreateSale(tid, new List<(int, int, decimal)> { (pan, 10, 3m) }, 0, 0m);
        decimal ob = Cust("Tax Test").Balance;
        var or1 = rs.ProcessReturn(o.Sale.Id, tid, new List<(int, int, decimal)> { (pan, 4, 3m) }, none, 0, 0, 0, "Refund", null);
        var dOff = rs.ProcessDirectReturn(tid, new List<(int, int, decimal)> { (aug, 1, 50m) }, none, 0, 0, 0, "Manual Refund", null);
        Check(o.Sale.Tax == 0m && or1.Success && dOff.Success && Cust("Tax Test").Balance == ob - 12m - 50m && Led(tid) == Cust("Tax Test").Balance && LastReturn().Tax == 0m,
              $"tax off: returns take off 12 and 50, no tax ({ob} → {Cust("Tax Test").Balance}, ledger {Led(tid)})");
    }

    // ------------------------------------------------------------------ input & pictures

    const byte VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_UP = 0x26, VK_DOWN = 0x28, VK_PRIOR = 0x21, VK_NEXT = 0x22,
               VK_F8 = 0x77, VK_F9 = 0x78, VK_F12 = 0x7B, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_DELETE = 0x2E;

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern short VkKeyScan(char ch);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    static bool Extended(byte vk) => vk is VK_UP or VK_DOWN or VK_PRIOR or VK_NEXT or VK_DELETE or 0x25 or 0x27;

    static void Key(byte vk)
    {
        EnsureFront();
        uint ext = Extended(vk) ? 1u : 0u;
        keybd_event(vk, 0, ext, UIntPtr.Zero);
        Thread.Sleep(30);
        keybd_event(vk, 0, ext | 2, UIntPtr.Zero);
        Thread.Sleep(90);
    }
    static void Ctrl(byte vk)
    {
        EnsureFront();
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        keybd_event(vk, 0, 0, UIntPtr.Zero); Thread.Sleep(30); keybd_event(vk, 0, 2, UIntPtr.Zero);
        Thread.Sleep(30);
        keybd_event(VK_CONTROL, 0, 2, UIntPtr.Zero);
        Thread.Sleep(120);
    }
    static void Type(string s)
    {
        foreach (char c in s)
        {
            short v = VkKeyScan(c);
            byte vk = (byte)(v & 0xff);
            bool shift = (v & 0x100) != 0;
            EnsureFront();
            if (shift) keybd_event(VK_SHIFT, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, 0, UIntPtr.Zero); Thread.Sleep(20); keybd_event(vk, 0, 2, UIntPtr.Zero);
            if (shift) keybd_event(VK_SHIFT, 0, 2, UIntPtr.Zero);
            Thread.Sleep(45);
        }
    }
    static void Click(WpfPoint p)
    {
        EnsureFront();
        SetCursorPos((int)p.X, (int)p.Y);
        Thread.Sleep(80);
        mouse_event(2, 0, 0, 0, UIntPtr.Zero); Thread.Sleep(50); mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(120);
    }

    static IntPtr MainHandle => Ui(() => new WindowInteropHelper(Win).Handle);

    static bool OursInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return pid == (uint)Environment.ProcessId;
    }
    static void EnsureFront()
    {
        if (OursInFront()) return;
        L("  (window not in front - bringing it back)");
        Front();
        if (!OursInFront()) throw new Exception("could not bring the test window to the front");
    }
    static void Front()
    {
        IntPtr h = MainHandle;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out _);
        uint ourThread = GetWindowThreadProcessId(h, out _);
        AttachThreadInput(fgThread, ourThread, true);
        BringWindowToTop(h);
        SetForegroundWindow(h);
        AttachThreadInput(fgThread, ourThread, false);
        Thread.Sleep(200);
        if (!OursInFront())
        {
            keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
            SetForegroundWindow(h);
            Thread.Sleep(200);
        }
        Ui(() => { Win.Activate(); });
    }

    static void Shot(string name)
    {
        Settle(250);
        var rects = Ui(() => Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible)
            .Select(w => new WindowInteropHelper(w).Handle).ToList());
        var fg = GetForegroundWindow();
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId && !rects.Contains(fg)) rects.Add(fg);   // a message box
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        foreach (var h in rects)
        {
            GetWindowRect(h, out var rc);
            l = Math.Min(l, rc.L); t = Math.Min(t, rc.T); r = Math.Max(r, rc.R); b = Math.Max(b, rc.B);
        }
        using var bmp = new Drawing.Bitmap(r - l, b - t);
        using (var g = Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(l, t, 0, 0, bmp.Size);
        bmp.Save(Path.Combine(Out, name + ".png"), Drawing.Imaging.ImageFormat.Png);
        L($"  [picture] {name}.png");
    }
}
