using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.IntegrationTests.Support;

// Models the pre-migration writer: its SQL neither reads nor writes LoadoutRevision.
internal sealed class LegacyLoadoutWriterContext(DbContextOptions<TranscendenceContext> options)
    : TranscendenceContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.Entity<MatchParticipant>().Ignore(p => p.LoadoutRevision);
        model.Model.RemoveAnnotation(LoadoutRevisionModel.Annotation);
    }
}
