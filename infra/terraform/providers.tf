# Provedor da AWS. Com localstack = true, toda chamada vai para o LocalStack (http://localhost:4566), que imita a AWS
# dentro do Docker: nada é criado na nuvem e nada é cobrado.
# Credenciais NUNCA aqui: variáveis de ambiente (AWS_ACCESS_KEY_ID/AWS_SECRET_ACCESS_KEY; no LocalStack, "test"/"test"),
# perfil do AWS CLI (AWS_PROFILE) ou papel IAM da máquina.
provider "aws" {
  region = var.regiao

  # O LocalStack não tem conta de verdade nem serviço de metadados: pula as conferências que só a AWS responde
  skip_credentials_validation = var.localstack
  skip_metadata_api_check     = var.localstack
  skip_requesting_account_id  = var.localstack

  dynamic "endpoints" {
    for_each = var.localstack ? [var.localstack_url] : []
    content {
      sqs        = endpoints.value
      sns        = endpoints.value
      iam        = endpoints.value
      sts        = endpoints.value
      cloudwatch = endpoints.value
    }
  }

  # Etiquetas em todo recurso: quem criou, para quê, em que ambiente (custo e limpeza ficam fáceis)
  default_tags {
    tags = {
      projeto        = "aikit"
      componente     = "ingestao"
      ambiente       = var.ambiente
      gerenciado_por = "terraform"
    }
  }
}
