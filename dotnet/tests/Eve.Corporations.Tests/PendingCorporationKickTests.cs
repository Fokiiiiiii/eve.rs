namespace Eve.Corporations.Tests;

public sealed class PendingCorporationKickTests
{
    [PgFact]
    public async Task Pending_removal_survives_reopening_and_applies_once_when_the_member_can_leave()
    {
        await using var rig = await Rig.CreateAsync();
        const long npc = 1_000_044;
        await rig.SeedNpcCorporationAsync(npc);
        var director = await rig.CharacterAsync("Test Director");
        var member = await rig.CharacterAsync("Test Member");
        var corp = await rig.Store.CreateAsync(director,
            new NewCorporation("Corporation Test", "CRPT", "", "", 0m), "pending-kick");
        var application = await rig.Store.ApplyAsync(member, corp.Id, "");
        await rig.Store.RespondAsync(director, application, 6, "", "");
        await rig.Store.RespondAsync(member, application, 2, "", "");

        Assert.Null(await rig.Store.RequestMemberKickAsync(director, member, npc, static () => true));
        Assert.Null(await rig.Store.RequestMemberKickAsync(director, member, npc, static () => true));
        var reopened = rig.ReopenStore();
        Assert.Equal((member, director), Assert.Single(await reopened.PendingAutoKicksAsync(corp.Id)));
        Assert.Empty(await reopened.PendingAutoKicksAsync(npc));
        Assert.Null(await reopened.ApplyPendingMemberKickAsync(member, static () => false));
        Assert.Equal(corp.Id, (await reopened.MemberAsync(member))!.CorporationId);

        Assert.NotNull(await reopened.ApplyPendingMemberKickAsync(member, static () => true));
        Assert.Null(await reopened.ApplyPendingMemberKickAsync(member, static () => true));
        Assert.Empty(await rig.Store.PendingAutoKicksAsync(corp.Id));
        Assert.Equal(npc, (await rig.Characters.GetAsync(member))!.CorporationId);
    }
}
