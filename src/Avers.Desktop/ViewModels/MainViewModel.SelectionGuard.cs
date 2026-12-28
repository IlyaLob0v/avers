using Avers.Domain;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private bool _isReloading;
    internal bool IsReloading => _isReloading;

    public Street? SelectedStreet
    {
        get => _selectedStreet;
        set
        {
            if (ReferenceEquals(value, _selectedStreet)) return;
            if (!_holdRefresh && !_isReloading && User is not null
                && !TryLeaveEdits(() => { SelectedStreet = value; return Task.CompletedTask; }))
            { OnPropertyChanged(); return; }
            if (SetProperty(ref _selectedStreet, value)) OnSelectedStreetChanged(value);
        }
    }

    public House? SelectedHouse
    {
        get => _selectedHouse;
        set
        {
            if (ReferenceEquals(value, _selectedHouse)) return;
            if (!_holdRefresh && !_isReloading && User is not null
                && !TryLeaveEdits(() => { SelectedHouse = value; return Task.CompletedTask; }))
            { OnPropertyChanged(); return; }
            if (SetProperty(ref _selectedHouse, value)) OnSelectedHouseChanged(value);
        }
    }
}
