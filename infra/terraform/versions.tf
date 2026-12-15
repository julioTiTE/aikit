# Versões mínimas: o Terraform e o provedor da AWS mudam; fixar evita que um "terraform init" num dia novo traga
# uma versão que se comporta diferente. O .terraform.lock.hcl (gerado no init) fixa a versão exata.
terraform {
  required_version = ">= 1.6"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }

  # Estado LOCAL (terraform.tfstate, fora do Git): bom para laboratório. Em produção, estado remoto e com trava,
  # para duas pessoas não aplicarem ao mesmo tempo. Ex.:
  # backend "s3" {
  #   bucket       = "minha-org-terraform-estado"
  #   key          = "aikit/terraform.tfstate"
  #   region       = "us-east-1"
  #   use_lockfile = true
  # }
}
