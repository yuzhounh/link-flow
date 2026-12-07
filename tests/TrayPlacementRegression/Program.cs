using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal static class Program
{
    private const BindingFlags HiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static int matrixCases, popupCases;
    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            var file = Path.GetFullPath(args[0]);
            AssemblyLoadContext.Default.Resolving += (_, name) =>
            {
                var dependency = Path.Combine(Path.GetDirectoryName(file)!, name.Name + ".dll");
                return File.Exists(dependency) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(dependency) : null;
            };
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
            var helper = assembly.GetType(args[1], true)!;
            var calculate = helper.GetMethod("Calculate", HiddenStatic)!;
            Rect Place(Point anchor, Size size, Rect work, double gap) => (Rect)calculate.Invoke(null, new object[] { anchor, size, work, gap })!;
            foreach (double scale in new[] {1d,1.25,1.5,2})
            foreach (var bounds in new[] {new Rect(0,0,1920,1080),new Rect(-1920,0,1920,1080),new Rect(1920,-400,2560,1440)})
            foreach (string edge in new[] {"bottom","top","left","right"})
            foreach (double logicalHeight in new[] {150d,274,600})
            {
                double bar = 40*scale, gap = 6*scale;
                var work = bounds;
                if(edge=="bottom")work.Height-=bar;
                if(edge=="top"){work.Y+=bar;work.Height-=bar;}
                if(edge=="left"){work.X+=bar;work.Width-=bar;}
                if(edge=="right")work.Width-=bar;
                foreach(double along in new[] {.02,.5,.98})
                {
                    var anchor = edge switch {
                        "bottom" => new Point(bounds.Left+bounds.Width*along,bounds.Bottom-bar/2),
                        "top" => new Point(bounds.Left+bounds.Width*along,bounds.Top+bar/2),
                        "left" => new Point(bounds.Left+bar/2,bounds.Top+bounds.Height*along),
                        _ => new Point(bounds.Right-bar/2,bounds.Top+bounds.Height*along)};
                    var size = new Size(188*scale,Math.Min(logicalHeight*scale,work.Height-2*gap));
                    var result=Place(anchor,size,work,gap);
                    Check(work.Contains(result),"surface remains in target monitor work area");
                    if(edge=="bottom")Check(Near(result.Bottom,work.Bottom-gap),"bottom-taskbar visible gap excludes shadow padding");
                    if(edge=="top")Check(Near(result.Top,work.Top+gap),"top-taskbar menu opens below");
                    if(edge=="left")Check(Near(result.Left,work.Left+gap),"left-taskbar menu opens right");
                    if(edge=="right")Check(Near(result.Right,work.Right-gap),"right-taskbar menu opens left");
                    matrixCases++;
                }
            }
            var show=helper.GetMethod("Show",HiddenStatic)!;
            foreach(var screen in Forms.Screen.AllScreens)
            {
                var area=screen.WorkingArea;
                foreach(double scale in new[]{1d,1.25,1.5,2})
                foreach(int rows in new[]{3,9,30})
                foreach(var anchor in new[]{new Point(area.Left+8,area.Bottom+1),new Point(area.Right-8,area.Bottom+1),new Point(area.Left+8,area.Top-1),new Point(area.Right-8,area.Top-1)})
                {
                    var popup=new ContextMenu { StaysOpen=true, HasDropShadow=false, Opacity=0 };
                    popup.Resources=new ResourceDictionary { Source=new Uri(args[2],UriKind.Relative) };
                    foreach(var key in new[]{"ElevatedSurfaceBrush","PanelBrush","InputSurfaceBrush","MenuSeparatorBrush"})popup.Resources[key]=Brushes.White;
                    foreach(var key in new[]{"TextPrimaryBrush","TextSecondaryBrush","TextBrush","SecondaryTextBrush","MenuHoverTextBrush"})popup.Resources[key]=Brushes.Black;
                    popup.Style=(Style)popup.Resources[typeof(ContextMenu)];
                    popup.Items.Add(new MenuItem {Header="打开窗口"});
                    for(int i=1;i<rows-1;i++)popup.Items.Add(new MenuItem {Header="菜单项 "+i});
                    popup.Items.Add(new MenuItem {Header="退出"});
                    popup.LayoutTransform=new ScaleTransform(scale,scale);
                    try
                    {
                        show.Invoke(null,new object[]{popup,anchor});
                        for(int i=0;i<5;i++)Pump();
                        popup.UpdateLayout();
                        var surface=FindSurface(popup)??throw new InvalidOperationException("surface missing");
                        var p=surface.PointToScreen(new Point());var q=surface.PointToScreen(new Point(surface.ActualWidth,surface.ActualHeight));
                        var measured=new Rect(p,q);
                        var expected=Place(anchor,measured.Size,new Rect(area.X,area.Y,area.Width,area.Height),6*VisualTreeHelper.GetDpi(popup).DpiScaleY);
                        Check(Math.Abs(expected.X-measured.X)<=1.5&&Math.Abs(expected.Y-measured.Y)<=1.5,"native popup visible surface matches anchored position");
                        var usable=new Rect(area.X-1,area.Y-1,area.Width+2,area.Height+2);
                        Check(usable.Contains(measured),"actual visible surface fits work area, including long menus");
                        popup.HorizontalOffset+=31;
                        for(int i=0;i<5;i++)Pump();
                        var stable=surface.PointToScreen(new Point());
                        Check(Math.Abs(stable.X-measured.X)<=1.5&&Math.Abs(stable.Y-measured.Y)<=1.5,"captured anchor survives a framework reposition");
                        Check(surface.CornerRadius==new CornerRadius(12),"surface corners retained");
                        var first=(MenuItem)popup.Items[0];first.ApplyTemplate();
                        var row=(Border)first.Template.FindName("Row",first);
                        Check(row.CornerRadius==new CornerRadius(6),"highlight corners retained");
                        popupCases++;
                    }
                    finally { popup.IsOpen=false;Pump(); }
                }
            }
            Console.WriteLine($"PASS: {matrixCases} placement matrix cases (100/125/150/200%, four taskbar edges, negative monitor origins), {popupCases} actual popup geometry cases (menu layout scales; installed monitor DPI), corners 12/6 retained.");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally{app.Shutdown();}
    }
    private static Border? FindSurface(DependencyObject root)
    {
        if(root is Border border&&border.CornerRadius.TopLeft==12&&border.Margin.Top==20)return border;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var found=FindSurface(VisualTreeHelper.GetChild(root,i));if(found!=null)return found;}
        return null;
    }
    private static void Pump(){var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
    private static bool Near(double a,double b)=>Math.Abs(a-b)<.01;
    private static void Check(bool ok,string name){if(!ok)throw new InvalidOperationException(name);}
}
