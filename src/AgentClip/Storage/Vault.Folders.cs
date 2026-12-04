using System.Text;

namespace AgentClip;

internal sealed record FolderGrant(string Access, string Name, string Token, string Path, string Identity)
{
    internal static ClipError Conflict() => new("folder_name_conflict", "This folder name is already bound to another directory.",
        "Choose a different name or remove the old grant through agentclip roots remove.");
}

internal sealed partial class Vault
{
    internal List<FolderGrant> Folders(string? access = null) => Guard(() =>
    {
        using var c = Open();
        using var cmd = Statement(c, null, """
            SELECT access,name,token,folder,identity FROM folder_grants
            WHERE workspace=$w AND ($a IS NULL OR access=$a) ORDER BY access,name
            """, ("$w",policy.Workspace), ("$a",access));
        using var rows = cmd.ExecuteReader();
        var result = new List<FolderGrant>();
        while (rows.Read())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                Encoding.UTF8.GetString(Unwrap((byte[])rows[3])), rows.GetString(4)));
        return result;
    });

    internal FolderGrant GrantFolder(string access, string name, string path, string identity) => Guard(() =>
    {
        using var c = Open();
        using var tx = c.BeginTransaction(deferred:false);
        using var find = Statement(c, tx, "SELECT token,identity FROM folder_grants WHERE workspace=$w AND access=$a AND name=$n",
            ("$w",policy.Workspace), ("$a",access), ("$n",name));
        string token = Guid.NewGuid().ToString("N");
        bool found;
        using (var row = find.ExecuteReader())
        {
            found = row.Read();
            if (found)
            {
                if (row.GetString(1) != identity) throw FolderGrant.Conflict();
                token = row.GetString(0);
            }
        }
        if (!found)
        {
            if (Number(c, tx, "SELECT count(*) FROM folder_grants WHERE workspace=$w AND access=$a",
                ("$w",policy.Workspace), ("$a",access)) >= 64) throw Limit("This workspace already has 64 folders for this access mode.");
            Exec(c, tx, "INSERT INTO folder_grants(workspace,access,name,token,folder,identity) VALUES($w,$a,$n,$t,$p,$i)",
                ("$w",policy.Workspace), ("$a",access), ("$n",name), ("$t",token),
                ("$p",Wrap(Encoding.UTF8.GetBytes(path))), ("$i",identity));
        }
        tx.Commit();
        return new FolderGrant(access,name,token,path,identity);
    });

    internal bool RevokeFolder(string access, string name) => Guard(() =>
    {
        using var c = Open();
        return Exec(c, null, "DELETE FROM folder_grants WHERE workspace=$w AND access=$a AND name=$n",
            ("$w",policy.Workspace), ("$a",access), ("$n",name)) != 0;
    });
}
