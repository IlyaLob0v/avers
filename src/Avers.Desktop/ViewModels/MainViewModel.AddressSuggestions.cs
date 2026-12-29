using Avers.Domain;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public IEnumerable<string> FindStreetSuggestions => Streets.Select(street => street.Name);

    public IEnumerable<string> FindHouseSuggestions => string.IsNullOrWhiteSpace(FindStreet) ? []
        : _houses.Where(house => house.Street.Name.Contains(FindStreet.Trim(), StringComparison.CurrentCultureIgnoreCase))
            .Select(house => house.Number).Distinct().OrderBy(number => number, NaturalOrder.Instance);

    partial void OnFindStreetChanged(string value)
    {
        OnPropertyChanged(nameof(FindHouseSuggestions));
        InvalidateSubscriberSearch();
    }

    partial void OnFindHouseChanged(string value) => InvalidateSubscriberSearch();
    partial void OnFindSectionChanged(string value) => InvalidateSubscriberSearch();
    partial void OnFindApartmentChanged(string value)
    {
        TicketsScreen.ClearRepeatCallTickets();
        InvalidateSubscriberSearch();
    }

    partial void OnFindQueryChanged(string value) => InvalidateSubscriberSearch();
    partial void OnSearchModeChanged(SearchMode value) => InvalidateSubscriberSearch();

    private void InvalidateSubscriberSearch()
    {
        if (HasSelectedSubscriber || !(HasSearchMatches || FindCommand.IsRunning ||
            OpenSearchMatchCommand.IsRunning || FindApartmentInCurrentHouseCommand.IsRunning)) return;
        // Инвалидирует и ответ поиска, и загрузку карточки, начатую по старому запросу.
        ClearSubscriberSelection();
        Status = "Условия поиска изменены. Нажмите Enter или «Найти».";
    }
}
