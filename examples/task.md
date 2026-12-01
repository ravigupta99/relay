# Add a cancel-order operation to the orders API and client

Implement Azure DevOps work item https://dev.azure.com/contoso/Orders/_workitems/edit/12345; its acceptance criteria are
the definition of done.

- The API lives in https://dev.azure.com/contoso/Orders/_git/orders-api and the client library in
  https://github.com/contoso/orders-client. Both start from `main`.
- Follow the API design guide: https://learn.microsoft.com/azure/architecture/best-practices/api-design
- The client gets the method only after the API operation exists.
- The nightly release pipeline https://dev.azure.com/contoso/Orders/_build?definitionId=42 has been failing since the
  last schema change; include it in the final status.
