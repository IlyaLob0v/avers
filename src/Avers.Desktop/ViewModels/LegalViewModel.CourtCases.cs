using System.Collections.ObjectModel;
using Avers.Desktop.Data;
using Avers.Domain;

namespace Avers.Desktop.ViewModels;

public sealed partial class LegalViewModel
{
    public ObservableCollection<CourtCase> CourtCases { get; } = [];
    private CourtCase? _selectedCourtCase;
    private long _caseRevision;
    private bool _savingCourtCase;
    private bool _isNewCourtCaseDraft;
    private CourtCase? _caseBeforeNew;
    private CourtCase? _caseSelectionToRestore;
    private int _caseLoadVersion;
    private bool _reloadingCourtCases;
    private CourtCaseEdit? _courtCaseBaseline;
    private sealed record CourtCaseEdit(int Id, string Order, string Date, string Court, string Amount,
        string Status, string Duty, string WritTo, string WritDate, string Receipts, string Notes);

    private CourtCaseEdit CaptureCourtCase() => new(_caseId, CaseOrder, CaseDate, CaseCourt, CaseAmount,
        CaseStatus, CaseDuty, CaseWritTo, CaseWritDate, CaseReceipts, CaseNotes);

    internal bool HasCourtCaseEdits => _isNewCourtCaseDraft || _courtCaseBaseline is not null && CaptureCourtCase() != _courtCaseBaseline;
    internal void DiscardCourtCaseEdits()
    {
        if (_isNewCourtCaseDraft)
        {
            _selectedCourtCase = _caseBeforeNew;
            OnPropertyChanged(nameof(SelectedCourtCase));
        }
        BindCourtCase();
    }

    public CourtCase? SelectedCourtCase
    {
        get => _selectedCourtCase;
        set
        {
            if (ReferenceEquals(_selectedCourtCase, value)) return;
            if (!_reloadingCourtCases && !shell.TryLeaveEdits(() => { SelectedCourtCase = value; return Task.CompletedTask; }))
            {
                OnPropertyChanged();
                return;
            }
            if (SetProperty(ref _selectedCourtCase, value)) BindCourtCase();
        }
    }

    private void ResetCourtCases()
    {
        ++_caseLoadVersion;
        var previous = _caseSelectionToRestore ?? _selectedCourtCase;
        _reloadingCourtCases = true;
        try
        {
            CourtCases.Clear();
            _selectedCourtCase = previous?.SubscriberId == SelectedDebtor?.SubscriberId
                ? previous : SelectedDebtor?.CourtCase;
            if (_selectedCourtCase is { } latest) CourtCases.Add(latest);
        }
        finally { _reloadingCourtCases = false; }
        OnPropertyChanged(nameof(SelectedCourtCase));
        BindCourtCase();
    }

    private async Task LoadCourtCasesAsync()
    {
        var version = ++_caseLoadVersion;
        var debtor = SelectedDebtor;
        var user = shell.User;
        if (debtor is null || user is null) return;
        try
        {
            var cases = await shell.Store.LoadCourtCasesAsync(debtor.SubscriberId);
            if (version != _caseLoadVersion || SelectedDebtor != debtor || shell.User != user) return;
            // Запоздалый ответ не заменяет уже введённые сотрудником поля.
            if (HasCourtCaseEdits) return;
            var keep = SelectedCourtCase?.Id;
            _reloadingCourtCases = true;
            try
            {
                CourtCases.Clear();
                foreach (var item in cases) CourtCases.Add(item);
                _selectedCourtCase = CourtCases.FirstOrDefault(c => c.Id == keep) ?? CourtCases.FirstOrDefault();
            }
            finally { _reloadingCourtCases = false; }
            OnPropertyChanged(nameof(SelectedCourtCase));
            BindCourtCase();
        }
        catch (StoreException e)
        {
            if (version == _caseLoadVersion && shell.User == user && SelectedDebtor == debtor) shell.Status = e.Message;
        }
    }
}
