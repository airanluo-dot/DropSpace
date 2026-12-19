Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class OwnScreen {
  [StructLayout(LayoutKind.Sequential)]public struct Point {public int X,Y;}
  [StructLayout(LayoutKind.Sequential)]public struct Rect {public int L,T,R,B;}
  [DllImport("user32")]static extern bool GetClientRect(IntPtr h,out Rect r);
  [DllImport("user32")]static extern bool ClientToScreen(IntPtr h,ref Point p);
  [DllImport("user32")]static extern IntPtr WindowFromPoint(Point p);
  [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr h,out int id);
  [DllImport("user32")]public static extern bool IsIconic(IntPtr h);
  [DllImport("user32")]public static extern bool ShowWindowAsync(IntPtr h,int mode);
  delegate bool Loop(IntPtr w,IntPtr p);
  [DllImport("user32")]static extern bool EnumWindows(Loop fn,IntPtr p);
  [DllImport("user32")]static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32")]static extern int GetWindowRgnBox(IntPtr w,out Rect area);
  [DllImport("user32",EntryPoint="GetWindowLongPtrW")]static extern IntPtr Style(IntPtr w,int index);
  [DllImport("user32")]public static extern bool SetForegroundWindow(IntPtr w);
  [DllImport("user32",EntryPoint="PostMessageW")]public static extern bool Post(IntPtr w,uint msg,IntPtr arg,IntPtr data);
  public static IntPtr FindOwnedWindow(int pid) {
    IntPtr selected=IntPtr.Zero; long largest=0;
    EnumWindows((w,p)=>{
      int id;
      GetWindowThreadProcessId(w,out id); if(id!=pid||!IsWindowVisible(w))return true;
      Rect b,region; if(!GetClientRect(w,out b))return true;
      long style=Style(w,-20).ToInt64();
      int kind=GetWindowRgnBox(w,out region);
      Console.WriteLine("Test process window {0}x{1} style {2:x} region {3}",b.R,b.B,style,kind);
      long size=(long)b.R*b.B;
      if ((style&0x80)==0 && b.R>550 && b.B>400 && size>largest){largest=size;selected=w;}
      return true;
    },IntPtr.Zero);
    return selected;
  }
  public static int[] Read(IntPtr h,int pid){
    Point p=new Point();
    Rect rect;
    if(!ClientToScreen(h,ref p)||!GetClientRect(h,out rect))return null;
    int width=Math.Min(1024,p.X+rect.R)-Math.Max(p.X,0);
    int height=Math.Min(768,p.Y+rect.B)-Math.Max(p.Y,0);
    p.X=Math.Max(0,p.X);p.Y=Math.Max(0,p.Y);
    if(width<200||height<120)return null;
    int id;
    foreach(var x in new int[]{p.X+50,p.X+width/2,p.X+width-50})
    foreach(var y in new int[]{p.Y+80,p.Y+height/2,p.Y+height-88}){
      GetWindowThreadProcessId(WindowFromPoint(new Point{X=x,Y=y}),out id);if(pid!=id)return null;
    }
    return new int[]{p.X+40,p.Y+72,width-80,height-156};
  }
}
'@
