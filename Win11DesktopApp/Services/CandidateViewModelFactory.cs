using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Services
{
    public sealed class CandidateViewModelFactory
    {
        private readonly CandidateService _candidateService;
        private readonly EmployeeService _employeeService;
        private readonly ActivityLogService _activityLogService;
        private readonly CompanyService _companyService;

        public CandidateViewModelFactory(
            CandidateService candidateService,
            EmployeeService employeeService,
            ActivityLogService activityLogService,
            CompanyService companyService)
        {
            _candidateService = candidateService;
            _employeeService = employeeService;
            _activityLogService = activityLogService;
            _companyService = companyService;
        }

        public AddCandidateViewModel CreateAddCandidate()
        {
            return new AddCandidateViewModel(_candidateService, _employeeService, _activityLogService, CandidateWishes.FirmsOf(_companyService));
        }

        public CandidateDetailsViewModel CreateCandidateDetails(string candidateFolder)
        {
            return new CandidateDetailsViewModel(candidateFolder, _candidateService, _activityLogService, _employeeService, CandidateWishes.FirmsOf(_companyService));
        }
    }
}
