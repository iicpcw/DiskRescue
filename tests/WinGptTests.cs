using System;
using System.IO;
using System.Linq;
using System.Text;

class WinGptTests
{
    static void Require(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    static void Main() {
        foreach(int sector in new[]{512,4096}) {
            int last=255;
            byte[] disk=new byte[(last+1)*sector];
            disk[510]=0x55; disk[511]=0xaa; disk[450]=0xee; disk[454]=1; disk[458]=255;
            Guid guid=Guid.NewGuid();
            byte[] table=new byte[16384];
            Guid.NewGuid().ToByteArray().CopyTo(table,0);
            Guid.NewGuid().ToByteArray().CopyTo(table,16);
            BitConverter.GetBytes(40L).CopyTo(table,32); BitConverter.GetBytes(80L).CopyTo(table,40);
            Action<int> copy = lba => {
                int first=lba==1 ? 2 : last-table.Length/sector;
                byte[] header=new byte[sector];
                Encoding.ASCII.GetBytes("EFI PART").CopyTo(header,0);
                BitConverter.GetBytes(65536).CopyTo(header,8);
                BitConverter.GetBytes(92).CopyTo(header,12);
                BitConverter.GetBytes((long)lba).CopyTo(header,24);
                BitConverter.GetBytes((long)(lba==1?last:1)).CopyTo(header,32);
                BitConverter.GetBytes(34L).CopyTo(header,40);
                BitConverter.GetBytes(222L).CopyTo(header,48);
                guid.ToByteArray().CopyTo(header,56);
                BitConverter.GetBytes((long)first).CopyTo(header,72);
                BitConverter.GetBytes(128).CopyTo(header,80);
                BitConverter.GetBytes(128).CopyTo(header,84);
                BitConverter.GetBytes(Matching.Crc(table,table.Length)).CopyTo(header,88);
                BitConverter.GetBytes(Matching.Crc(header,92)).CopyTo(header,16);
                header.CopyTo(disk,lba*sector);
                table.CopyTo(disk,first*sector);
            };
            copy(1); copy(last);
            ReadBlock read=(offset, dest, count) => Buffer.BlockCopy(disk,(int)offset,dest,0,count);
            Func<string> inspect=()=>GptTables.Inspect(disk.Length,sector,read);
            byte[] before=(byte[])disk.Clone();
            Require(inspect().Contains("元数据检查通过"),inspect());
            Require(disk.SequenceEqual(before),"mutation");
            Require(GptTables.Plan(disk.Length,sector,read).Mode=="gpt","plan");
            disk[sector+16]^=1;
            Require(inspect().Contains("表头 CRC") && inspect().Contains("备份表（LBA 255）  ·  通过"),inspect());
            copy(1);
            disk[(last-1)*sector]^=1;
            Require(inspect().Contains("条目表 CRC") && inspect().Contains("主表（LBA 1）  ·  通过"),inspect());
            copy(last);
            disk[510]=0;
            Require(inspect().Contains("未能确认") && inspect().Contains("未读到有效"),inspect());
            disk[510]=0x55;
            table[56]=1; copy(last);
            Require(inspect().Contains("内容不一致"),inspect());
            Array.Copy(table,0,table,128,128);
            Guid.NewGuid().ToByteArray().CopyTo(table,144);
            copy(last); copy(1);
            Require(inspect().Contains("重叠"),inspect());
            try { GptTables.Plan(disk.Length,sector,read); throw new Exception("Plan accepted overlap"); }
            catch (IOException) {}
            Console.WriteLine("PASS  "+sector+"  PMBR, CRC, independent headers, content mismatch, overlap, no mutation");
        }
    }
}
