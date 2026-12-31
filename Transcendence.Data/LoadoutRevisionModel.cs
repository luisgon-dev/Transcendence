using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Data;

public static class LoadoutRevisionModel
{
    public const string Annotation = "Transcendence:LoadoutRevisionProtocol";
    public const int Version = 1;

    public static void Configure(ModelBuilder model)
    {
        // The design-time differ scaffolds this protocol's SQL through EF CLI. No volatile
        // column default: existing participants remain null without a table rewrite.
        model.HasAnnotation(Annotation, Version);
        var revision = model.Entity<MatchParticipant>().Property(p => p.LoadoutRevision);
        revision.ValueGeneratedOnAddOrUpdate();
        revision.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        revision.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        model.Entity<MatchParticipant>().ToTable(table => table.HasTrigger("TR_MatchParticipants_LoadoutRevision_Insert"));
    }
}
