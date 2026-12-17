using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal sealed record BindingFiles(string CSharp, string JavaScript, string Declarations, string TypeScript);

// Each invocation owns both emitters. Walk the contract once so validation,
// serialization registrations and client declarations share discovery order.
internal sealed class BindingGenerator(CSharpEmitter host, ClientEmitter client)
{
    internal BindingFiles Generate(BindingContract contract)
    {
        ContractValidator.ValidateExports(contract);
        var errors = ContractValidator.ValidateErrors(contract.Methods);
        client.WriteDesktop(contract.Framework, contract.Methods);
        foreach (var error in errors) client.WriteError(error);
        foreach (var export in contract.Methods)
        {
            ContractValidator.ValidateSignature(export.Method);
            host.WriteMethod(export);
            if (!export.Name.Contains('.')) client.WriteFunction(export);
        }
        client.WriteServices(contract.Methods);

        ContractValidator.ValidateMessageNames(contract.Messages);
        foreach (var message in contract.Messages)
        {
            var request = message.AllInterfaces.FirstOrDefault(i =>
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contract.RequestType));
            if (message.IsGenericType || message.IsAbstract)
                throw new InvalidOperationException($"Unsupported event or request type: {message}");

            var name = JavaScriptNames.Camel(message.Name);
            if (request is null)
            {
                host.WriteEvent(name, message);
                client.WriteEvent(name, message);
            }
            else
            {
                var result = request.TypeArguments[0];
                host.WriteRequest(name, message, result);
                client.WriteRequest(name, message, result);
            }
        }

        client.CompleteMessages();
        return new(host.Build(), client.JavaScript, client.Declarations, client.TypeScript);
    }
}
