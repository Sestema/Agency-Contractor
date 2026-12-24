using System;
using Npgsql;
using Win11DesktopApp.EmployeeModels;

namespace Win11DesktopApp.Services
{
    /// <summary>One employee in the index. The server writes the same row for an employee added on a phone.</summary>
    public static class PostgresEmployeeIndexSql
    {
        public const string Upsert = @"
INSERT INTO app.employee_index (
    unique_id, full_name, first_name, last_name, firm_name, employee_folder, employee_type, status,
    start_date, end_date, contract_type, position_title, position_number, phone, email,
    passport_number, visa_number, insurance_number, passport_expiry, visa_expiry, insurance_expiry,
    work_permit_name, work_permit_expiry, bank_account_number, bank_name,
    is_archived, archived_from_firm, photo_path, has_photo, has_passport, has_visa, has_insurance, updated_at,
    extras_version, source_json_utc, birth_date, has_rodne_cislo, rodne_cislo, gender, citizenship,
    passport_city, passport_country, passport_authority, visa_authority, visa_start_date, work_address_tag,
    highest_education_code, address_local_street, address_local_number, address_local_city, address_local_zip,
    address_abroad_street, address_abroad_number, address_abroad_city, address_abroad_zip,
    ignored_documents_json, custom_documents_json, firm_history_json
) VALUES (
    @uniqueId, @fullName, @firstName, @lastName, @firmName, @employeeFolder, @employeeType, @status,
    @startDate, @endDate, @contractType, @positionTitle, @positionNumber, @phone, @email,
    @passportNumber, @visaNumber, @insuranceNumber, @passportExpiry, @visaExpiry, @insuranceExpiry,
    @workPermitName, @workPermitExpiry, @bankAccountNumber, @bankName,
    @isArchived, @archivedFromFirm, @photoPath, @hasPhoto, @hasPassport, @hasVisa, @hasInsurance, @updatedAt,
    @extrasVersion, @sourceJsonUtc, @birthDate, @hasRodneCislo, @rodneCislo, @gender, @citizenship,
    @passportCity, @passportCountry, @passportAuthority, @visaAuthority, @visaStartDate, @workAddressTag,
    @highestEducationCode, @addressLocalStreet, @addressLocalNumber, @addressLocalCity, @addressLocalZip,
    @addressAbroadStreet, @addressAbroadNumber, @addressAbroadCity, @addressAbroadZip,
    @ignoredDocumentsJson, @customDocumentsJson, @firmHistoryJson
)
ON CONFLICT (unique_id) DO UPDATE SET
    full_name = EXCLUDED.full_name,
    first_name = EXCLUDED.first_name,
    last_name = EXCLUDED.last_name,
    firm_name = EXCLUDED.firm_name,
    employee_folder = EXCLUDED.employee_folder,
    employee_type = EXCLUDED.employee_type,
    status = EXCLUDED.status,
    start_date = EXCLUDED.start_date,
    end_date = EXCLUDED.end_date,
    contract_type = EXCLUDED.contract_type,
    position_title = EXCLUDED.position_title,
    position_number = EXCLUDED.position_number,
    phone = EXCLUDED.phone,
    email = EXCLUDED.email,
    passport_number = EXCLUDED.passport_number,
    visa_number = EXCLUDED.visa_number,
    insurance_number = EXCLUDED.insurance_number,
    passport_expiry = EXCLUDED.passport_expiry,
    visa_expiry = EXCLUDED.visa_expiry,
    insurance_expiry = EXCLUDED.insurance_expiry,
    work_permit_name = EXCLUDED.work_permit_name,
    work_permit_expiry = EXCLUDED.work_permit_expiry,
    bank_account_number = EXCLUDED.bank_account_number,
    bank_name = EXCLUDED.bank_name,
    is_archived = EXCLUDED.is_archived,
    archived_from_firm = EXCLUDED.archived_from_firm,
    photo_path = EXCLUDED.photo_path,
    has_photo = EXCLUDED.has_photo,
    has_passport = EXCLUDED.has_passport,
    has_visa = EXCLUDED.has_visa,
    has_insurance = EXCLUDED.has_insurance,
    updated_at = EXCLUDED.updated_at,
    extras_version = EXCLUDED.extras_version,
    source_json_utc = EXCLUDED.source_json_utc,
    birth_date = EXCLUDED.birth_date,
    has_rodne_cislo = EXCLUDED.has_rodne_cislo,
    rodne_cislo = EXCLUDED.rodne_cislo,
    gender = EXCLUDED.gender,
    citizenship = EXCLUDED.citizenship,
    passport_city = EXCLUDED.passport_city,
    passport_country = EXCLUDED.passport_country,
    passport_authority = EXCLUDED.passport_authority,
    visa_authority = EXCLUDED.visa_authority,
    visa_start_date = EXCLUDED.visa_start_date,
    work_address_tag = EXCLUDED.work_address_tag,
    highest_education_code = EXCLUDED.highest_education_code,
    address_local_street = EXCLUDED.address_local_street,
    address_local_number = EXCLUDED.address_local_number,
    address_local_city = EXCLUDED.address_local_city,
    address_local_zip = EXCLUDED.address_local_zip,
    address_abroad_street = EXCLUDED.address_abroad_street,
    address_abroad_number = EXCLUDED.address_abroad_number,
    address_abroad_city = EXCLUDED.address_abroad_city,
    address_abroad_zip = EXCLUDED.address_abroad_zip,
    ignored_documents_json = EXCLUDED.ignored_documents_json,
    custom_documents_json = EXCLUDED.custom_documents_json,
    firm_history_json = EXCLUDED.firm_history_json;";

        public static void AddParameters(NpgsqlCommand command, EmployeeIndexRow row, Func<string, string> toStoredPath)
        {
            command.Parameters.AddWithValue("uniqueId", row.UniqueId ?? string.Empty);
            command.Parameters.AddWithValue("fullName", row.FullName ?? string.Empty);
            command.Parameters.AddWithValue("firstName", row.FirstName ?? string.Empty);
            command.Parameters.AddWithValue("lastName", row.LastName ?? string.Empty);
            command.Parameters.AddWithValue("firmName", row.FirmName ?? string.Empty);
            command.Parameters.AddWithValue("employeeFolder", toStoredPath(row.EmployeeFolder));
            command.Parameters.AddWithValue("employeeType", row.EmployeeType ?? string.Empty);
            command.Parameters.AddWithValue("status", row.Status ?? string.Empty);
            command.Parameters.AddWithValue("startDate", row.StartDate ?? string.Empty);
            command.Parameters.AddWithValue("endDate", row.EndDate ?? string.Empty);
            command.Parameters.AddWithValue("contractType", row.ContractType ?? string.Empty);
            command.Parameters.AddWithValue("positionTitle", row.PositionTitle ?? string.Empty);
            command.Parameters.AddWithValue("positionNumber", row.PositionNumber ?? string.Empty);
            command.Parameters.AddWithValue("phone", row.Phone ?? string.Empty);
            command.Parameters.AddWithValue("email", row.Email ?? string.Empty);
            command.Parameters.AddWithValue("passportNumber", row.PassportNumber ?? string.Empty);
            command.Parameters.AddWithValue("visaNumber", row.VisaNumber ?? string.Empty);
            command.Parameters.AddWithValue("insuranceNumber", row.InsuranceNumber ?? string.Empty);
            command.Parameters.AddWithValue("passportExpiry", row.PassportExpiry ?? string.Empty);
            command.Parameters.AddWithValue("visaExpiry", row.VisaExpiry ?? string.Empty);
            command.Parameters.AddWithValue("insuranceExpiry", row.InsuranceExpiry ?? string.Empty);
            command.Parameters.AddWithValue("workPermitName", row.WorkPermitName ?? string.Empty);
            command.Parameters.AddWithValue("workPermitExpiry", row.WorkPermitExpiry ?? string.Empty);
            command.Parameters.AddWithValue("bankAccountNumber", row.BankAccountNumber ?? string.Empty);
            command.Parameters.AddWithValue("bankName", row.BankName ?? string.Empty);
            command.Parameters.AddWithValue("isArchived", row.IsArchived ? 1 : 0);
            command.Parameters.AddWithValue("archivedFromFirm", row.ArchivedFromFirm ?? string.Empty);
            command.Parameters.AddWithValue("photoPath", toStoredPath(row.PhotoPath));
            command.Parameters.AddWithValue("hasPhoto", row.HasPhoto ? 1 : 0);
            command.Parameters.AddWithValue("hasPassport", row.HasPassport ? 1 : 0);
            command.Parameters.AddWithValue("hasVisa", row.HasVisa ? 1 : 0);
            command.Parameters.AddWithValue("hasInsurance", row.HasInsurance ? 1 : 0);
            command.Parameters.AddWithValue("updatedAt", row.UpdatedAt ?? string.Empty);
            EmployeeIndexExtras.AddPostgresParameters(command, row);
        }
    }
}
