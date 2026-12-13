using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

class WinGuardTests {
 static DesktopDisk Make() {return new DesktopDisk { Number=1, Name="test", Id="A", Size=102400, Sector=512, Offline=true, LayoutKnown=true, Partitions=new DesktopPartition[0] };}
 static void Assert(bool ok,string field) {if(!ok)throw new Exception(field);}
 [STAThread] static void Main() {
 var a=Make(); var b=Make(); DesktopStorage.CheckSelection(a,b,true);
 foreach(var change in new Action<DesktopDisk>[]{x=>x.Id="B",x=>x.Path="other",x=>x.Serial="other",x=>x.ReadOnly=true,x=>x.Protected=true,x=>x.Offline=false,x=>x.LayoutKnown=false,x=>x.Style="GPT",x=>x.Partitions=new[]{new DesktopPartition()}}){
 b=Make(); change(b);try{DesktopStorage.CheckSelection(a,b,true);throw new Exception("accepted invalid target");}catch(IOException){}
 }
 a.Offline=false;
 var part=new DesktopPartition{FileSystem="NTFS",VolumePath="path"};
 Assert(DesktopStorage.CanEditVolume(a,part),"NTFS");
 part.VolumePath=null;Assert(!DesktopStorage.CanEditVolume(a,part),"missing volume path");
 var plan=Imaging.Plan(102400,512,"0,4-7,199");
 Assert(Program.WriteCoverage(plan).Contains("LBA 0, 4-7, 199"),"range");
 plan.Mode="used";
 Assert(Program.WriteCoverage(plan).Contains("LBA 0-199"),"used");
 using(var window=new RescueWindow(true)){
 var flags=BindingFlags.NonPublic|BindingFlags.Instance;
 var list=(ListBox)typeof(RescueWindow).GetField("disks",flags).GetValue(window);
 var set=typeof(RescueWindow).GetMethod("SetInventory",flags);
 set.Invoke(window,new object[]{new[]{Make()},0});
 Assert(list.SelectedIndex==-1,"missing");
 list.SelectedIndex=0;
 set.Invoke(window,new object[]{new[]{Make()},1});
 Assert(list.SelectedIndex==0,"same");
 b=Make();b.Id="reused";
 set.Invoke(window,new object[]{new[]{b},1});
 Assert(list.SelectedIndex==-1,"reused");
 }
 Console.WriteLine("PASS  target identity, protection, layout, write LBA, volume eligibility, refresh selection");
 }}
