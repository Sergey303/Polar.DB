using Polar.DB.Typed;
using Polar.DB.Typed.Transactions;
using Xunit;

namespace Polar.DB.Tests;

public sealed class CoordinatedBatchRecoveryTests
{
    private sealed record Item(int Id,string Text);
    private static DbSet<Item> Open(CoordinatedDatabase db,string name)=>db.OpenTable<Item>(o=>o.Name(name)
        .UseKey(x=>x.Id).EnableDeletion().UseIndex("text",x=>x.Text));
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarBatchRecovery",Guid.NewGuid().ToString("N"));

    private static void PublishInterrupted(string root)
    {
        using var db=new CoordinatedDatabase(root);
        var a=Open(db,"a"); var b=Open(db,"b");
        db.BeginBatch().Append(a,new Item(1,"old")).Append(b,new Item(1,"old")).Commit();
        a.Index("text").Checkpoint(); b.Index("text").Checkpoint();
        db.AfterPublicationStep=step=>{if(step==-1)throw new IOException("stop before writes");};
        Assert.Throws<IOException>(()=>db.BeginBatch().Replace(a,new Item(1,"long replacement"))
            .Delete(b,1).Append(b,new Item(2,"new")).Commit());
    }

    [Fact]
    public void PartialPhysicalRecordAndRepeatedReplayAreIdempotent()
    {
        string root=NewPath();
        try
        {
            PublishInterrupted(root);
            string journal=Path.Combine(root,RedoJournal.FileName);
            byte[] bytes=File.ReadAllBytes(journal);
            var first=RedoJournal.Load(root).Entries[0];
            using(var file=File.Open(Path.Combine(root,first.Table,"data-00.bin"),FileMode.Append))
            {
                file.Write(first.Payload.AsSpan(0,first.Payload.Length/2));file.Flush(true);
            }
            using(var db=new CoordinatedDatabase(root))
            {
                Assert.Equal("long replacement",Open(db,"a").GetByKey(1).Text);
                Assert.Equal(new Item(2,"new"),Assert.Single(Open(db,"b").All()));
            }
            string a=Path.Combine(root,"a","data-00.bin"),b=Path.Combine(root,"b","data-00.bin");
            byte[] aBytes=File.ReadAllBytes(a),bBytes=File.ReadAllBytes(b);
            File.WriteAllBytes(journal,bytes); // completed data, surviving commit record
            using(var db=new CoordinatedDatabase(root))
            {
                Assert.Equal("long replacement",Open(db,"a").GetByKey(1).Text);
                Assert.Equal(new Item(2,"new"),Assert.Single(Open(db,"b").All()));
            }
            Assert.Equal(aBytes,File.ReadAllBytes(a));Assert.Equal(bBytes,File.ReadAllBytes(b));
            Assert.False(File.Exists(journal));
        }
        finally {Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorruptJournalOrForeignTailBlocksRecoveryBeforeAnyTargetChanges(bool journalDamage)
    {
        string root=NewPath();
        try
        {
            PublishInterrupted(root);
            string journal=Path.Combine(root,RedoJournal.FileName);
            string first=Path.Combine(root,"a","data-00.bin");
            byte[] before=File.ReadAllBytes(first);
            if(journalDamage)
            {
                byte[] bytes=File.ReadAllBytes(journal); bytes[12]^=1;File.WriteAllBytes(journal,bytes);
            }
            else
            {
                var second=RedoJournal.Load(root).Entries[1];
                using var file=File.Open(Path.Combine(root,"b","data-00.bin"),FileMode.Append);
                file.WriteByte((byte)(second.Payload[0]^255));file.Flush(true);
            }
            Assert.Throws<InvalidDataException>(()=>new CoordinatedDatabase(root));
            Assert.Equal(before,File.ReadAllBytes(first));
            Assert.True(File.Exists(journal));
        }
        finally {Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForeignOrObsoleteJournalIsRejected(bool foreign)
    {
        string root=NewPath(),other=NewPath();
        try
        {
            PublishInterrupted(root);
            byte[] journal=File.ReadAllBytes(Path.Combine(root,RedoJournal.FileName));
            string target=foreign?other:root;
            if(foreign)
            {
                PublishInterrupted(other);
                Assert.NotEqual(RedoJournal.Load(root).DatabaseId,RedoJournal.Load(other).DatabaseId);
            }
            else
            {
                using var db=new CoordinatedDatabase(root);
                var a=Open(db,"a");
                Assert.Equal(2L,db.CommittedRevision);
                db.BeginBatch().Append(a,new Item(3,"later")).Commit();
                Assert.Equal(3L,db.CommittedRevision);
            }
            File.WriteAllBytes(Path.Combine(target,RedoJournal.FileName),journal);
            string data=Path.Combine(target,"a","data-00.bin");
            byte[] before=File.ReadAllBytes(data);
            Assert.Throws<InvalidDataException>(()=>new CoordinatedDatabase(target));
            Assert.Equal(before,File.ReadAllBytes(data));
        }
        finally
        {
            Directory.Delete(root,true);
            if(Directory.Exists(other))Directory.Delete(other,true);
        }
    }

    [Fact]
    public void AbandonedTemporaryJournalIsNotACommit()
    {
        string root=NewPath();
        try
        {
            using(var db=new CoordinatedDatabase(root))
            {
                db.BeginBatch().Append(Open(db,"a"),new Item(1,"old")).Commit();
            }
            File.WriteAllBytes(Path.Combine(root,RedoJournal.FileName+".tmp"),new byte[16]);
            using(var db=new CoordinatedDatabase(root))
                Assert.Equal("old",Open(db,"a").GetByKey(1).Text);
        }
        finally {Directory.Delete(root,true);}
    }
}
