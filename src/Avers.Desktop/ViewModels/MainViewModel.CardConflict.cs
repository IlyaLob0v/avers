using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCardConflictNotice))]
    private string _cardConflictNotice = "";
    public bool HasCardConflictNotice => CardConflictNotice.Length != 0;

    private void ReconcileCardDraft(Subscriber current)
    {
        var baseline = _cardEditBaseline!;
        var draft = CaptureCardEdits();
        var identityBaseline = _subscriberIdentityBaseline!;
        var identityDraft = CaptureSubscriberIdentity();
        _cardEditorSource = current;
        BindCardEditors();
        var changed = new List<string>();

        T Reconcile<T>(string label, T original, T mine, T saved)
        {
            var equal = EqualityComparer<T>.Default;
            if (!equal.Equals(original, saved))
            {
                var value = saved is bool isLegal ? (isLegal ? "юрлицо" : "физлицо") : saved?.ToString();
                changed.Add($"{label}: {(string.IsNullOrEmpty(value) ? "пусто" : value)}");
            }
            return equal.Equals(original, mine) ? saved : mine;
        }

        EditContractNumber = Reconcile("Номер договора", baseline.Number, draft.Number, EditContractNumber);
        EditContractDate = Reconcile("Дата договора", baseline.Signed, draft.Signed, EditContractDate);
        EditContractTerminated = Reconcile("Дата расторжения", baseline.Ended, draft.Ended, EditContractTerminated);
        EditContractHolder = Reconcile("С кем заключён", baseline.Holder, draft.Holder, EditContractHolder);
        EditNotes = Reconcile("Примечание", baseline.Notes, draft.Notes, EditNotes);
        EditBenefit = Reconcile("Льгота", baseline.Benefit, draft.Benefit, EditBenefit);
        EditIsLegalEntity = Reconcile("Тип клиента", baseline.IsLegalEntity, draft.IsLegalEntity, EditIsLegalEntity);
        EditInn = Reconcile("ИНН", baseline.Inn, draft.Inn, EditInn);
        EditKpp = Reconcile("КПП", baseline.Kpp, draft.Kpp, EditKpp);
        EditOgrn = Reconcile("ОГРН", baseline.Ogrn, draft.Ogrn, EditOgrn);
        EditLegalAddress = Reconcile("Юридический адрес", baseline.LegalAddress, draft.LegalAddress, EditLegalAddress);
        EditDirector = Reconcile("Руководитель", baseline.Director, draft.Director, EditDirector);
        EditSubscriberLastName = Reconcile("Фамилия", identityBaseline.LastName ?? "", identityDraft.LastName ?? "", EditSubscriberLastName);
        EditSubscriberFirstName = Reconcile("Имя", identityBaseline.FirstName ?? "", identityDraft.FirstName ?? "", EditSubscriberFirstName);
        EditSubscriberPatronymic = Reconcile("Отчество", identityBaseline.Patronymic ?? "", identityDraft.Patronymic ?? "", EditSubscriberPatronymic);
        EditSubscriberPhone = Reconcile("Телефон", identityBaseline.Phone ?? "", identityDraft.Phone ?? "", EditSubscriberPhone);
        EditSubscriberAccount = Reconcile("Лицевой счёт", identityBaseline.Account ?? "", identityDraft.Account ?? "", EditSubscriberAccount);
        EditSubscriberPzhreuIndex = Reconcile("Индекс ПЖРЭУ", identityBaseline.PzhreuIndex ?? "", identityDraft.PzhreuIndex ?? "", EditSubscriberPzhreuIndex);
        EditSubscriberPzhreuAccount = Reconcile("Счёт ПЖРЭУ", identityBaseline.PzhreuAccount ?? "", identityDraft.PzhreuAccount ?? "", EditSubscriberPzhreuAccount);
        EditSubscriberOekAccount = Reconcile("Счёт ОЭК", identityBaseline.OekAccount ?? "", identityDraft.OekAccount ?? "", EditSubscriberOekAccount);

        CardConflictNotice = "Карточка изменилась. " + (changed.Count == 0 ? "" : "Сохранённые значения: " + string.Join("; ", changed) + ". ")
            + "Ваши правки остались в полях. Сверьте их и нажмите «Сохранить».";
    }
}
