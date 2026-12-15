# infra/terraform: filas de indexação do AiKit na AWS (ou no LocalStack)

Cria, como código: fila SQS de indexação + fila de erros (redrive policy), alerta (CloudWatch → SNS → e-mail) e as
políticas IAM de menor privilégio para a API (publicar) e o worker (consumir).

```powershell
# Laboratório (casa, com Docker): o script sobe o LocalStack, aplica e liga a API e o worker nas filas
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Com aws

# Na mão
docker compose --profile aws up -d
$env:AWS_ACCESS_KEY_ID="test"; $env:AWS_SECRET_ACCESS_KEY="test"; $env:AWS_REGION="us-east-1"
terraform -chdir=infra/terraform init
terraform -chdir=infra/terraform plan      # mostra o que vai criar
terraform -chdir=infra/terraform apply     # cria (pede "yes")
terraform -chdir=infra/terraform output variaveis_aikit
terraform -chdir=infra/terraform destroy   # apaga tudo
```

`terraform fmt` e `terraform validate` funcionam também no escritório (o binário do Terraform não precisa de Docker).
Conceitos, experimentos e o aviso sobre o LocalStack: [docs/AMBIENTES.md](../../docs/AMBIENTES.md#8-terraform--localstack-filas-sqs).
