using Npgsql;

internal static class AdminGoods
{
    internal record StorageRate(int? Rate,long? Revision);
    internal record Change(string Label,bool Permitted,long Revision);

    internal static void Map(RouteGroupBuilder group,NpgsqlDataSource db)
    {
        group.MapGet("/magasinage",async(CancellationToken ct)=>{
            await using var cmd=db.CreateCommand("""
                SELECT c.storage_daily_xof,c.storage_revision,e.at,a.login,e.previous,e.rate
                FROM company c LEFT JOIN storage_rate_event e ON true LEFT JOIN company_admin a ON a.id=e.actor
                ORDER BY e.revision DESC LIMIT 50
                """);
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            await rows.ReadAsync(ct);
            var rate=rows.GetInt32(0);
            var revision=rows.GetInt64(1);
            var events=new List<object>();
            do {
                if(!rows.IsDBNull(2)) events.Add(new {at=rows.GetDateTime(2),actor=rows.GetString(3),
                    previous=rows.GetInt32(4),rate=rows.GetInt32(5)});
            } while(await rows.ReadAsync(ct));
            return Results.Ok(new {rate,revision,events});
        });
        group.MapPost("/magasinage",async(StorageRate input,HttpContext ctx,CancellationToken ct)=>{
            if(input.Rate is null or <0 || input.Revision is null or <0) return Results.BadRequest();
            await using var conn=await db.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            if(!await AdminAccess.SetActor(conn,tx,ctx,ct)) return Results.Unauthorized();
            await using var cmd=new NpgsqlCommand("""
                WITH old AS (SELECT storage_revision,storage_daily_xof FROM company
                    WHERE storage_revision=@rev AND storage_daily_xof<>@rate FOR UPDATE),
                changed AS (UPDATE company c SET storage_revision=c.storage_revision+1,storage_daily_xof=@rate
                    FROM old WHERE c.storage_revision=old.storage_revision
                    RETURNING c.storage_revision,old.storage_daily_xof)
                INSERT INTO storage_rate_event(revision,actor,previous,rate)
                SELECT storage_revision,current_setting('transport.admin_id')::uuid,storage_daily_xof,@rate FROM changed
                """,conn,tx);
            cmd.Parameters.AddWithValue("rate",input.Rate.Value);
            cmd.Parameters.AddWithValue("rev",input.Revision.Value);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1) return Results.Conflict(new {detail="Tarif identique ou modifié. Actualiser le tarif."});
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        group.MapGet("/marchandises",async(CancellationToken ct)=>{
            await using var cmd=db.CreateCommand("SELECT label,permitted,revision FROM freight_goods ORDER BY label");
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            var goods=new List<object>();
            while(await rows.ReadAsync(ct))
                goods.Add(new {label=rows.GetString(0),permitted=rows.GetBoolean(1),revision=rows.GetInt64(2)});
            return Results.Ok(goods);
        });
        group.MapGet("/marchandises/historique",async(string label,long? before,CancellationToken ct)=>{
            if(string.IsNullOrWhiteSpace(label) || label.Length>100 || before is <=0)
                return Results.BadRequest(new {detail="Marchandise ou révision invalide."});
            await using var cmd=db.CreateCommand("""
                SELECT e.revision,e.recorded_at,a.login,e.previous,e.permitted
                FROM freight_goods_event e JOIN company_admin a ON a.id=e.admin_id
                WHERE e.label=@label AND (@before IS NULL OR e.revision<@before)
                ORDER BY e.revision DESC LIMIT 51
                """);
            cmd.Parameters.AddWithValue("label",label);
            cmd.Parameters.AddWithValue("before",NpgsqlTypes.NpgsqlDbType.Bigint,(object?)before ?? DBNull.Value);
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            var events=new List<object>();
            while(events.Count<50 && await rows.ReadAsync(ct))
                events.Add(new {revision=rows.GetInt64(0),at=rows.GetDateTime(1),actor=rows.GetString(2),
                    previous=rows.IsDBNull(3)?(bool?)null:rows.GetBoolean(3),permitted=rows.GetBoolean(4)});
            return Results.Ok(new {events,more=await rows.ReadAsync(ct)});
        });
        group.MapPost("/marchandises",async(Change input,HttpContext ctx,CancellationToken ct)=>{
            var label=input.Label?.Trim();
            if(string.IsNullOrEmpty(label) || label.Length>100 || input.Revision<0)
                return Results.BadRequest(new {detail="Vérifier le libellé de la marchandise."});
            await using var conn=await db.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            if(!await AdminAccess.SetActor(conn,tx,ctx,ct)) return Results.Unauthorized();
            var change=input.Revision==0
                ? "INSERT INTO freight_goods(label,permitted) VALUES(@label,@allowed) ON CONFLICT DO NOTHING"
                : "UPDATE freight_goods SET permitted=@allowed,revision=revision+1 WHERE label=@label AND revision=@rev AND permitted<>@allowed";
            await using var cmd=new NpgsqlCommand(change,conn,tx);
            cmd.Parameters.AddWithValue("label",label);
            cmd.Parameters.AddWithValue("allowed",input.Permitted);
            cmd.Parameters.AddWithValue("rev",input.Revision);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)
                return Results.Conflict(new {detail="Catalogue modifié ou règle déjà appliquée. Actualiser le catalogue."});
            cmd.CommandText="""
                INSERT INTO freight_goods_event(label,admin_id,previous,permitted,revision)
                SELECT label,current_setting('transport.admin_id')::uuid,
                    CASE WHEN @rev>0 THEN NOT permitted END,permitted,revision FROM freight_goods WHERE label=@label
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }
}
