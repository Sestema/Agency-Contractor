using System;
using System.Collections.Generic;
using System.IO;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class FileBusyRetryTests
    {
        [Fact]
        public void BusyFile_IsWrittenOnALaterTry()
        {
            var tries = 0;
            var waits = new List<int>();

            EmployeeService.RetryWhileFileBusy(() =>
            {
                tries++;
                if (tries < 3)
                    throw new SafeFileRecoveryException("employee.json", "employee.recovery.json");
            }, waits.Add, "employee.json");

            Assert.Equal(3, tries);
            Assert.Equal(new[] { 250, 500 }, waits);
        }

        [Fact]
        public void StillBusy_GivesUpAfterAllTries()
        {
            var tries = 0;
            var waits = new List<int>();

            Assert.Throws<IOException>(() => EmployeeService.RetryWhileFileBusy(() =>
            {
                tries++;
                throw new IOException("locked");
            }, waits.Add, "employee.json"));

            Assert.Equal(EmployeeService.FileBusyRetryDelaysMs.Length + 1, tries);
            Assert.Equal(EmployeeService.FileBusyRetryDelaysMs, waits);
        }

        [Fact]
        public void OtherErrors_AreNotRetried()
        {
            var tries = 0;
            Assert.Throws<InvalidOperationException>(() => EmployeeService.RetryWhileFileBusy(() =>
            {
                tries++;
                throw new InvalidOperationException("bad data");
            }, _ => { }, "employee.json"));
            Assert.Equal(1, tries);
        }
    }
}
