using System;
using System.Collections.Generic;
using Siemens.Engineering.AddIn;
using Siemens.Engineering.AddIn.Menu;

namespace TiaAssistant.AddIn
{
    public class AssistantProvider : ProjectTreeAddInProvider
    {
        public AssistantProvider()
        {
            PetLauncher.EnsureRunning();
        }

        protected override IEnumerable<ContextMenuAddIn> GetContextMenuAddIns()
        {
            yield return new AssistantContextMenu();
        }
    }
}
