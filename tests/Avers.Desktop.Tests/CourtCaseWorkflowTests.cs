using Avalonia.Headless.XUnit;
using Avers.Data;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class CourtCaseWorkflowTests
{
    [AvaloniaFact]
    public async Task StaleCaseSave_KeepsDraftAndColleaguesChanges()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var legal = app.Vm.LegalScreen;
        legal.SelectedDebtor = legal.Debtors.First(d => d.CourtCase is not null);
        var subscriberId = legal.SelectedDebtor!.SubscriberId;
        app.WithDb(db =>
        {
            var current = CourtCases.Load(db, subscriberId).First();
            current.Notes = "Уже сохранено коллегой";
            Assert.Null(CourtCases.Save(db, subscriberId, current, "Другой юрист", DateTimeOffset.UtcNow));
        });
        legal.CaseNotes = "Мой несохранённый текст";

        await legal.SaveCourtCaseCommand.ExecuteAsync(null);

        Assert.Equal("Мой несохранённый текст", legal.CaseNotes);
        Assert.Contains("измен", app.Vm.Status);
        app.WithDb(db => Assert.Equal("Уже сохранено коллегой", CourtCases.Load(db, subscriberId).First().Notes));
    }

    [AvaloniaFact]
    public async Task NewCase_KeepsOlderCaseSelectable_AndSavesEditsToChosenCase()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var legal = app.Vm.LegalScreen;
        legal.SelectedDebtor = legal.Debtors.First(d => d.CourtCase is not null);
        var older = legal.CaseOrder;
        legal.NewCourtCaseCommand.Execute(null);
        legal.CaseOrder = "2-новое/2026";
        legal.CaseDate = "01.08.2026";
        await legal.SaveCourtCaseCommand.ExecuteAsync(null);
        Assert.Equal(2, legal.CourtCases.Count);

        legal.SelectedCourtCase = legal.CourtCases.Single(c => c.OrderNumber == older);
        legal.CaseNotes = "Правка именно прежнего дела";
        await legal.SaveCourtCaseCommand.ExecuteAsync(null);

        Assert.Equal(older, legal.SelectedCourtCase!.OrderNumber);
        Assert.Equal("Правка именно прежнего дела", legal.CaseNotes);
        Assert.NotEqual("Правка именно прежнего дела", legal.CourtCases.Single(c => c.OrderNumber == "2-новое/2026").Notes);
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;
        await legal.PrintEnforcementCommand.ExecuteAsync(null);
        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(opened.Single(), false);
        Assert.Contains($"судебного приказа № {older} от", word.MainDocumentPart!.Document!.Body!.InnerText);
    }

    [AvaloniaFact]
    public async Task FilterAndSelection_WithDraft_KeepContextUntilDiscarded()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);
        var legal = app.Vm.LegalScreen;
        var selected = legal.SelectedDebtor;
        legal.CaseNotes = "Черновик";
        legal.AddressFilter = "Новый адрес";
        Assert.Equal("", legal.AddressFilter);
        Assert.Equal("Черновик", legal.CaseNotes);
        Assert.True(app.Vm.HasPendingEditTransition);
        app.Vm.StayWithEditsCommand.Execute(null);
        legal.SelectedDebtor = legal.Debtors.First(d => d != selected);
        Assert.Same(selected, legal.SelectedDebtor);
        await app.Vm.DiscardEditsAndContinueCommand.ExecuteAsync(null);
        Assert.NotSame(selected, legal.SelectedDebtor);
        Assert.NotEqual("Черновик", legal.CaseNotes);
    }

    [AvaloniaFact]
    public async Task NewDraft_LeavingModuleAndSave_ContinuesWithPersistedCase()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var legal = app.Vm.LegalScreen;
        legal.NewCourtCaseCommand.Execute(null);
        legal.CaseOrder = "2-сохранить/2026";
        legal.CaseDate = "01.08.2026";
        app.Go(AppModule.Legal);
        Assert.Equal(AppModule.Claim, app.Vm.Module);
        Assert.True(app.Vm.HasPendingEditTransition);

        await app.Vm.SaveEditsAndContinueCommand.ExecuteAsync(null);

        Assert.Equal(AppModule.Legal, app.Vm.Module);
        Assert.Contains(legal.CourtCases, c => c.OrderNumber == "2-сохранить/2026");
    }

    [AvaloniaFact]
    public async Task Refresh_WithUnsavedCourtCase_AsksBeforeReplacingDraft()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);
        var legal = app.Vm.LegalScreen;
        legal.CaseNotes = "Несохранённые сведения по делу";

        await legal.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("Несохранённые сведения по делу", legal.CaseNotes);
        Assert.True(app.Vm.HasPendingEditTransition);
    }
}
